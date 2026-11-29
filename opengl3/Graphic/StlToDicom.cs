using FellowOakDicom;
using FellowOakDicom.IO.Buffer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using FellowOakDicom.Imaging;

namespace opengl3
{
    /// <summary>
    /// Перевод STL-модели в серию срезов DICOM (КТ): вокселы внутри модели = inside, снаружи = outside.
    /// То же, что делал test_voxels.py (meshlib + pydicom), но на C# с fo-dicom.
    ///
    /// Внутренность определяется по чётности пересечений: каждый срез Z режется плоскостью, по сечению модели
    /// строится контур, и строки Y заполняются между парами пересечений. Модель должна быть замкнутой
    /// (без дыр), иначе в срезах появятся полосы.
    ///
    /// Пример:
    ///   StlToDicom.Convert("calibr_model_navig_v1.stl", "dicom_series_mask");
    ///   var ct = DicomSorter.LoadAndSortSlices("dicom_series_mask");
    /// </summary>
    public static class StlToDicom
    {
        /// <summary>
        /// Перевести STL в серию DICOM.
        /// </summary>
        /// <param name="stl_path">файл STL (двоичный или текстовый), единицы - мм</param>
        /// <param name="out_dir">папка для срезов; старые slice_*.dcm в ней удаляются</param>
        /// <param name="voxel_size">размер вокселя, мм; 0 - подобрать так, чтобы вокселей было около target_voxels</param>
        /// <param name="target_voxels">желаемое число вокселей при автоматическом размере (как suggestVoxelSize(mesh, 1e7))</param>
        /// <param name="padding_vox">пустая рамка вокруг модели, вокселей</param>
        /// <returns>число записанных срезов</returns>
        public static int Convert(string stl_path, string out_dir, double voxel_size = 0, double target_voxels = 1e7,
            int padding_vox = 3, byte inside = 255, byte outside = 0)
        {
            var tris = ReadStl(stl_path);
            if (tris.Count == 0) throw new Exception("в STL нет треугольников: " + stl_path);

            // границы модели
            double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue };
            double[] mx = { double.MinValue, double.MinValue, double.MinValue };
            foreach (var t in tris)
            {
                for (int k = 0; k < 9; k++)
                {
                    int a = k % 3;
                    if (t[k] < mn[a]) mn[a] = t[k];
                    if (t[k] > mx[a]) mx[a] = t[k];
                }
            }
            double sx = mx[0] - mn[0], sy = mx[1] - mn[1], sz = mx[2] - mn[2];
            if (voxel_size <= 0)
            {
                voxel_size = Math.Pow(Math.Max(sx * sy * sz, 1e-9) / target_voxels, 1.0 / 3.0);
            }
            double vs = voxel_size;

            int nx = (int)Math.Ceiling(sx / vs) + 2 * padding_vox;
            int ny = (int)Math.Ceiling(sy / vs) + 2 * padding_vox;
            int nz = (int)Math.Ceiling(sz / vs) + 2 * padding_vox;
            if ((nx * ny) % 2 == 1) nx++;   // данные пикселей DICOM должны быть чётной длины
            if (nx > 65535 || ny > 65535) throw new Exception("срез слишком большой, увеличьте voxel_size");

            // центр вокселя (0,0,0)
            double ox = mn[0] - padding_vox * vs + vs / 2;
            double oy = mn[1] - padding_vox * vs + vs / 2;
            double oz = mn[2] - padding_vox * vs + vs / 2;

            Console.WriteLine("StlToDicom: треугольников " + tris.Count + "; размер модели " + R(sx) + " x " + R(sy) + " x " + R(sz)
                + " мм; воксель " + R(vs) + " мм; сетка " + nx + " x " + ny + " x " + nz);

            Directory.CreateDirectory(out_dir);
            foreach (var f in Directory.GetFiles(out_dir, "slice_*.dcm")) File.Delete(f);

            var studyUid = DicomUID.Generate();
            var seriesUid = DicomUID.Generate();
            var frameUid = DicomUID.Generate();

            // треугольники по возрастанию нижней границы Z - для быстрого отбора пересекающих срез
            tris.Sort((a, b) => Math.Min(a[2], Math.Min(a[5], a[8])).CompareTo(Math.Min(b[2], Math.Min(b[5], b[8]))));
            var active = new List<float[]>();
            int next = 0;

            var rows = new List<double>[ny];
            for (int y = 0; y < ny; y++) rows[y] = new List<double>();
            var pixels = new byte[nx * ny];
            long inside_count = 0;

            for (int z = 0; z < nz; z++)
            {
                // плоскость чуть смещена, чтобы не попадать точно в вершины
                double zc = oz + z * vs + vs * 1e-6;

                while (next < tris.Count && Math.Min(tris[next][2], Math.Min(tris[next][5], tris[next][8])) <= zc)
                {
                    active.Add(tris[next]);
                    next++;
                }
                active.RemoveAll(t => Math.Max(t[2], Math.Max(t[5], t[8])) < zc);

                for (int y = 0; y < ny; y++) rows[y].Clear();

                foreach (var t in active)
                {
                    double x0, y0, x1, y1;
                    if (!SliceTriangle(t, zc, out x0, out y0, out x1, out y1)) continue;
                    // отрезок сечения: пересечения со строками Y (полуоткрытый интервал - вершина считается один раз)
                    if (y0 > y1) { var tx = x0; x0 = x1; x1 = tx; var ty = y0; y0 = y1; y1 = ty; }
                    if (y1 - y0 < 1e-12) continue;
                    int ya = (int)Math.Ceiling((y0 - oy) / vs);
                    int yb = (int)Math.Ceiling((y1 - oy) / vs) - 1;
                    if (ya < 0) ya = 0;
                    if (yb > ny - 1) yb = ny - 1;
                    for (int y = ya; y <= yb; y++)
                    {
                        double yc = oy + y * vs;
                        if (yc < y0 || yc >= y1) continue;
                        rows[y].Add(x0 + (x1 - x0) * (yc - y0) / (y1 - y0));
                    }
                }

                for (int i = 0; i < pixels.Length; i++) pixels[i] = outside;
                for (int y = 0; y < ny; y++)
                {
                    var xs = rows[y];
                    if (xs.Count < 2) continue;
                    xs.Sort();
                    for (int k = 0; k + 1 < xs.Count; k += 2)
                    {
                        int xa = (int)Math.Ceiling((xs[k] - ox) / vs);
                        int xb = (int)Math.Ceiling((xs[k + 1] - ox) / vs) - 1;
                        if (xa < 0) xa = 0;
                        if (xb > nx - 1) xb = nx - 1;
                        for (int x = xa; x <= xb; x++)
                        {
                            pixels[y * nx + x] = inside;
                            inside_count++;
                        }
                    }
                }

                WriteSlice(Path.Combine(out_dir, "slice_" + (z + 1).ToString("0000") + ".dcm"), pixels, nx, ny, vs,
                    ox, oy, oz + z * vs, z + 1, studyUid, seriesUid, frameUid);
            }

            Console.WriteLine("StlToDicom: записано срезов " + nz + " в " + out_dir + "; объём модели "
                + R(inside_count * vs * vs * vs / 1000.0) + " см^3");
            return nz;
        }

        /// <summary>отрезок пересечения треугольника с плоскостью z = zc</summary>
        static bool SliceTriangle(float[] t, double zc, out double x0, out double y0, out double x1, out double y1)
        {
            x0 = y0 = x1 = y1 = 0;
            int n = 0;
            for (int e = 0; e < 3; e++)
            {
                int a = e * 3, b = ((e + 1) % 3) * 3;
                double za = t[a + 2] - zc, zb = t[b + 2] - zc;
                if ((za < 0 && zb >= 0) || (za >= 0 && zb < 0))
                {
                    double k = za / (za - zb);
                    double x = t[a] + (t[b] - t[a]) * k;
                    double y = t[a + 1] + (t[b + 1] - t[a + 1]) * k;
                    if (n == 0) { x0 = x; y0 = y; } else { x1 = x; y1 = y; }
                    n++;
                }
            }
            return n == 2;
        }

        static void WriteSlice(string path, byte[] pixels, int nx, int ny, double vs, double x0, double y0, double z0,
            int number, DicomUID studyUid, DicomUID seriesUid, DicomUID frameUid)
        {
            var ds = new DicomDataset(DicomTransferSyntax.ExplicitVRLittleEndian);
            ds.AddOrUpdate(DicomTag.SOPClassUID, DicomUID.CTImageStorage);
            ds.AddOrUpdate(DicomTag.SOPInstanceUID, DicomUID.Generate());
            ds.AddOrUpdate(DicomTag.StudyInstanceUID, studyUid);
            ds.AddOrUpdate(DicomTag.SeriesInstanceUID, seriesUid);
            ds.AddOrUpdate(DicomTag.FrameOfReferenceUID, frameUid);
            ds.AddOrUpdate(DicomTag.PatientName, "Anonymous");
            ds.AddOrUpdate(DicomTag.PatientID, "123456");
            ds.AddOrUpdate(DicomTag.Modality, "CT");
            ds.AddOrUpdate(DicomTag.SeriesDescription, "STL mask");
            ds.AddOrUpdate(DicomTag.InstanceNumber, number.ToString(CultureInfo.InvariantCulture));

            // геометрия: центр первого пикселя, строки вдоль X, столбцы вдоль Y, срезы вдоль Z
            ds.AddOrUpdate(DicomTag.PixelSpacing, D(vs) + "\\" + D(vs));
            ds.AddOrUpdate(DicomTag.SliceThickness, D(vs));
            ds.AddOrUpdate(DicomTag.ImagePositionPatient, D(x0) + "\\" + D(y0) + "\\" + D(z0));
            ds.AddOrUpdate(DicomTag.ImageOrientationPatient, "1\\0\\0\\0\\1\\0");
            ds.AddOrUpdate(DicomTag.SliceLocation, D(z0));

            // 8 бит без знака, окно 0..255 (как в test_voxels.py)
            ds.AddOrUpdate(DicomTag.Rows, (ushort)ny);
            ds.AddOrUpdate(DicomTag.Columns, (ushort)nx);
            ds.AddOrUpdate(DicomTag.SamplesPerPixel, (ushort)1);
            ds.AddOrUpdate(DicomTag.PhotometricInterpretation, "MONOCHROME2");
            ds.AddOrUpdate(DicomTag.BitsAllocated, (ushort)8);
            ds.AddOrUpdate(DicomTag.BitsStored, (ushort)8);
            ds.AddOrUpdate(DicomTag.HighBit, (ushort)7);
            ds.AddOrUpdate(DicomTag.PixelRepresentation, (ushort)0);
            ds.AddOrUpdate(DicomTag.WindowCenter, "127.5");
            ds.AddOrUpdate(DicomTag.WindowWidth, "255");
            ds.AddOrUpdate(DicomTag.RescaleIntercept, "0");
            ds.AddOrUpdate(DicomTag.RescaleSlope, "1");

            var pd = DicomPixelData.Create(ds, true);
            pd.AddFrame(new MemoryByteBuffer((byte[])pixels.Clone()));
            new DicomFile(ds).Save(path);
        }

        // ---------- чтение STL ----------
        /// <summary>треугольники как float[9]: x0,y0,z0, x1,y1,z1, x2,y2,z2</summary>
        public static List<float[]> ReadStl(string path)
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 84)
            {
                uint n = BitConverter.ToUInt32(bytes, 80);
                if (84L + 50L * n == bytes.Length) return ReadBinary(bytes, (int)n);
            }
            return ReadAscii(Encoding.ASCII.GetString(bytes));
        }

        static List<float[]> ReadBinary(byte[] b, int n)
        {
            var tris = new List<float[]>(n);
            for (int i = 0; i < n; i++)
            {
                int off = 84 + i * 50 + 12;   // пропускаем нормаль
                var t = new float[9];
                for (int k = 0; k < 9; k++) t[k] = BitConverter.ToSingle(b, off + 4 * k);
                tris.Add(t);
            }
            return tris;
        }

        static List<float[]> ReadAscii(string text)
        {
            var tris = new List<float[]>();
            var v = new List<float>(9);
            foreach (var line in text.Split('\n'))
            {
                var s = line.Trim();
                if (!s.StartsWith("vertex", StringComparison.OrdinalIgnoreCase)) continue;
                var p = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 4) continue;
                for (int k = 1; k <= 3; k++) v.Add(float.Parse(p[k], NumberStyles.Float, CultureInfo.InvariantCulture));
                if (v.Count == 9)
                {
                    tris.Add(v.ToArray());
                    v.Clear();
                }
            }
            return tris;
        }

        static string D(double x) => x.ToString("0.######", CultureInfo.InvariantCulture);
        static string R(double x) => Math.Round(x, 3).ToString(CultureInfo.InvariantCulture);
    }
}

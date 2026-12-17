using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FellowOakDicom;
using FellowOakDicom.Imaging;
using FellowOakDicom.Imaging.Codec;

namespace opengl3
{
    /// <summary>CtVolumeHu из файлов DICOM (fo-dicom): по папке или по уже загруженным срезам</summary>
    public static class CtVolumeHuDicom
    {
        /// <summary>одна серия срезов из папки (самая большая группа с одинаковыми UID, размером и ориентацией, без топограмм)</summary>
        public static CtVolumeHu FromFolder(string dir, out string err)
        {
            err = null;
            var headers = new List<CtSliceInfo>();
            var keys = new List<string>();
            foreach (var file in Directory.GetFiles(dir))
            {
                DicomDataset ds;
                try { ds = DicomFile.Open(file).Dataset; }
                catch { continue; }
                if (!ds.TryGetValues<double>(DicomTag.ImagePositionPatient, out double[] ipp) ||
                    !ds.TryGetValues<double>(DicomTag.ImageOrientationPatient, out double[] iop) || ipp.Length < 3 || iop.Length < 6) continue;
                if (ds.TryGetValues<string>(DicomTag.ImageType, out string[] it) && it.Any(t => t != null && t.ToUpper().Contains("LOCALIZER"))) continue;
                var series = ds.GetSingleValueOrDefault(DicomTag.SeriesInstanceUID, "");
                var rws = ds.GetSingleValueOrDefault<ushort>(DicomTag.Rows, 0);
                var cls = ds.GetSingleValueOrDefault<ushort>(DicomTag.Columns, 0);
                keys.Add(series + "|" + rws + "x" + cls + "|" + string.Join(";", iop.Take(6).Select(v => Math.Round(v, 3).ToString(CultureInfo.InvariantCulture))));
                headers.Add(new CtSliceInfo { Filename = file, Dataset = ds, ImagePositionPatient = ipp, ImageOrientationPatient = iop });
            }
            if (headers.Count < 10) { err = "в папке " + dir + " нет серии срезов КТ"; return null; }
            var main = keys.GroupBy(k => k).OrderByDescending(g => g.Count()).First().Key;
            var sl = new List<CtSliceInfo>();
            for (int i = 0; i < headers.Count; i++) if (keys[i] == main) sl.Add(headers[i]);
            return FromSlices(sl, Path.GetFileName(dir.TrimEnd('\\', '/')), out err);
        }

        /// <summary>по срезам, уже загруженным программой (текущее КТ)</summary>
        public static CtVolumeHu FromSlices(List<CtSliceInfo> sl, string name, out string err)
        {
            err = null;
            if (sl == null || sl.Count < 10) { err = "мало срезов КТ"; return null; }
            var ds0 = sl[0].Dataset;
            int rows = ds0.GetSingleValueOrDefault<ushort>(DicomTag.Rows, 0);
            int cols = ds0.GetSingleValueOrDefault<ushort>(DicomTag.Columns, 0);
            if (!ds0.TryGetValues<double>(DicomTag.PixelSpacing, out double[] ps) || ps.Length < 2) { err = "нет PixelSpacing"; return null; }
            string pos = ds0.GetSingleValueOrDefault(DicomTag.PatientPosition, "");
            var list = sl.ToList();
            return CtVolumeHu.FromGeometry(list.Select(s => s.ImagePositionPatient).ToArray(), list[0].ImageOrientationPatient, rows, cols, ps[0], ps[1],
                i => ReadHu(list[i].Dataset, rows, cols), pos, name);
        }

        static short[] ReadHu(DicomDataset ds, int rows, int cols)
        {
            if (ds.InternalTransferSyntax.IsEncapsulated) ds = ds.Clone(DicomTransferSyntax.ExplicitVRLittleEndian);
            double slope = ds.GetSingleValueOrDefault(DicomTag.RescaleSlope, 1.0);
            double icpt = ds.GetSingleValueOrDefault(DicomTag.RescaleIntercept, 0.0);
            var px = PixelDataFactory.Create(DicomPixelData.Create(ds), 0);
            int w = px.Width, h = px.Height;
            var a = new short[rows * cols];
            for (int y = 0; y < rows; y++)
                for (int x = 0; x < cols; x++)
                {
                    double val = (x < w && y < h) ? px.GetPixel(x, y) * slope + icpt : -1000;
                    a[y * cols + x] = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(val)));
                }
            return a;
        }
    }
}

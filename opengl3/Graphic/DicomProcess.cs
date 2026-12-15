using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using FellowOakDicom;
using FellowOakDicom.Imaging;
using Emgu.CV;
using Emgu.CV.Structure;
using System.Security.Cryptography;
using System.Data;
using System.IO;
using Emgu.CV.CvEnum;
using System.Runtime.InteropServices;
using Emgu.CV.Util;

namespace opengl3
{
    public class CtSliceFull
    {
        public List<CtSliceInfo>  SlicesAxial { get; set; }
        public List<Mat> SlicesAxial_mat { get; set; }
        public List<Mat> SlicesCoronal { get; set; }
        public List<Mat> SlicesSagital { get; set; }

        public byte[,,] VoxelModel { get; set; }

        public double pix_xy;
        public double pix_z;

        public double axial_koef;

        
    }

    public class CtSliceInfo
    {
        public string Filename { get; set; }
        public DicomDataset Dataset { get; set; }
        public double[] ImagePositionPatient { get; set; }
        public double[] ImageOrientationPatient { get; set; }
        public double SliceNormalProjection { get; set; } // Значение 'd'
        public Mat Image{ get; set; }

       
    }

    public class DicomSorter
    {

        public static CtSliceFull LoadFromVoxel(byte[,,] voxel_model,double vox_size)
        {
            var slices = new List<CtSliceInfo>();
            // Загружаем все DICOM файлы из директории
            
            int ind = 0;
            var pix_xy = 0.5;
            var pix_z = 0.5;


            var axial_mats = new List<Mat>();
            for (int z = 0; z < voxel_model.GetLength(2); z++)
            {
                var data_im = new byte[voxel_model.GetLength(1), voxel_model.GetLength(0),1];
                for (int x = 0; x < voxel_model.GetLength(0); x++)
                {

                    for (int y = 0; y < voxel_model.GetLength(1); y++)
                    {
                        data_im[y,x,0] = voxel_model[x,y,z];

                    }
                }
                var image = new Image<Gray, byte>(data_im);
                axial_mats.Add(image.Mat);
            }
                
                
                    

            double size_xy_to_z = pix_z / pix_xy;
            var slices_sec = compCoronalAndSagital(axial_mats, size_xy_to_z);
            GC.Collect();
            return new CtSliceFull
            {
                SlicesAxial = null,
                SlicesCoronal = slices_sec[0],
                SlicesSagital = slices_sec[1],
                SlicesAxial_mat = slices_sec[2],
                pix_xy = pix_xy,
                pix_z = pix_z,
                axial_koef = size_xy_to_z,

            };
        }
        public static CtSliceFull LoadAndSortSlices(string directoryPath)
        {
            // 1. Читаем только заголовки (пиксели не грузим), отбрасываем не-DICOM и файлы без геометрии
            var dicomFiles = Directory.GetFiles(directoryPath);//*.dcm
            var headers = new List<CtSliceInfo>();
            var groupKeys = new List<string>();
            foreach (var file in dicomFiles)
            {
                DicomDataset dataset;
                try { dataset = DicomFile.Open(file).Dataset; }
                catch { continue; } // не DICOM (DICOMDIR, txt и т.п.)

                if (!dataset.TryGetValues<double>(DicomTag.ImagePositionPatient, out double[] ipp) ||
                    !dataset.TryGetValues<double>(DicomTag.ImageOrientationPatient, out double[] iop) ||
                    ipp.Length < 3 || iop.Length < 6)
                    continue;

                // Обзорные снимки (топограммы / Scout / LOCALIZER) в стек срезов не берём
                if (dataset.TryGetValues<string>(DicomTag.ImageType, out string[] imageType) &&
                    imageType.Any(t => t != null && t.ToUpper().Contains("LOCALIZER")))
                    continue;

                var series = dataset.GetSingleValueOrDefault(DicomTag.SeriesInstanceUID, "");
                var rows = dataset.GetSingleValueOrDefault<ushort>(DicomTag.Rows, 0);
                var cols = dataset.GetSingleValueOrDefault<ushort>(DicomTag.Columns, 0);
                var iopKey = string.Join(";", iop.Take(6).Select(v => Math.Round(v, 3).ToString(System.Globalization.CultureInfo.InvariantCulture)));

                headers.Add(new CtSliceInfo
                {
                    Filename = file,
                    Dataset = dataset,
                    ImagePositionPatient = ipp,
                    ImageOrientationPatient = iop,
                });
                groupKeys.Add(series + "|" + rows + "x" + cols + "|" + iopKey);
            }

            if (headers.Count == 0)
                throw new Exception("В папке " + directoryPath + " не найдено срезов КТ с ImagePositionPatient/ImageOrientationPatient");

            // 2. Оставляем одну серию: самую большую группу с одинаковыми UID серии, размером и ориентацией
            var mainKey = groupKeys.GroupBy(k => k).OrderByDescending(g => g.Count()).First().Key;
            var slices = new List<CtSliceInfo>();
            for (int i = 0; i < headers.Count; i++)
                if (groupKeys[i] == mainKey) slices.Add(headers[i]);
            if (slices.Count != headers.Count)
                Console.WriteLine($"DicomSorter: взято {slices.Count} срезов основной серии, отброшено {headers.Count - slices.Count} файлов другой серии/размера/ориентации");

            // Нормаль = cross(rowDir, colDir) (у всех оставшихся срезов ориентация одинаковая)
            double[] rowDir = { slices[0].ImageOrientationPatient[0], slices[0].ImageOrientationPatient[1], slices[0].ImageOrientationPatient[2] };
            double[] colDir = { slices[0].ImageOrientationPatient[3], slices[0].ImageOrientationPatient[4], slices[0].ImageOrientationPatient[5] };
            double[] normal = CrossProduct(rowDir, colDir);

            foreach (var slice in slices)
                slice.SliceNormalProjection = DotProduct(slice.ImagePositionPatient, normal);

            var sortedSlices = slices.OrderBy(s => s.SliceNormalProjection).ToList();

            // 3. Размер пикселя в плоскости среза
            var pix_xy = 0.1;
            if (sortedSlices[0].Dataset.TryGetValues<double>(DicomTag.PixelSpacing, out double[] pixelSpacing) && pixelSpacing.Length > 0 && pixelSpacing[0] > 0)
                pix_xy = pixelSpacing[0];

            // 4. Шаг между срезами: медиана положительных расстояний (а не только последняя пара)
            var steps = new List<double>();
            for (int i = 1; i < sortedSlices.Count; i++)
            {
                double spacing = sortedSlices[i].SliceNormalProjection - sortedSlices[i - 1].SliceNormalProjection;
                if (spacing > 1e-6) steps.Add(spacing);
            }
            double pix_z;
            if (steps.Count > 0)
            {
                steps.Sort();
                pix_z = steps[steps.Count / 2];
            }
            else
            {
                pix_z = sortedSlices[0].Dataset.GetSingleValueOrDefault(DicomTag.SliceThickness, pix_xy);
                if (pix_z <= 0) pix_z = pix_xy;
            }
            if (steps.Count + 1 < sortedSlices.Count)
                Console.WriteLine($"DicomSorter: {sortedSlices.Count - steps.Count - 1} срезов с совпадающей позицией");

            double size_xy_to_z = pix_z / pix_xy;

            // 5. Грузим пиксели только для отобранных срезов
            var axial_mats = new List<Mat>();
            foreach (var slice in sortedSlices)
            {
                slice.Image = LoadDicomAndConvertToMat(slice.Filename);
                axial_mats.Add(slice.Image);
            }

            var slices_sec = compCoronalAndSagital(axial_mats, size_xy_to_z);
            GC.Collect();
            return new CtSliceFull
            {
                SlicesAxial = sortedSlices,
                SlicesCoronal = slices_sec[0],
                SlicesSagital = slices_sec[1],
                SlicesAxial_mat = axial_mats,
                pix_xy = pix_xy,
                pix_z = pix_z,
                axial_koef = size_xy_to_z,
                
            };
        }
        public static byte[,,] compVoxelModel(List<CtSliceInfo> cts)
        {
            var data_axial = new List<byte[,]>();
            for (int i = 0; i < cts.Count; i++)
            {
                data_axial.Add((byte[,])cts[i].Image.GetData());
            }

            var data_coronal = new List<Mat>();

            var voxel_model = new byte[data_axial[0].GetLength(0), data_axial[0].GetLength(1),data_axial.Count];

            for (int z = 0; z < cts.Count; z++)                
            {
                for (int x = 0; x < data_axial[0].GetLength(1); x++)
                {
                    for (int y = 0; y < data_axial[0].GetLength(0); y++)
                    {
                        voxel_model[x,y, z] = data_axial[z][y, x];
                    }
                }
            }
            GC.Collect();
            return voxel_model;
        }

        

        public static List<List<Mat>> compCoronalAndSagital(List<Mat>  axial_mats, double size_xy_to_z)
        {
            var data_axial = new List<byte[,]>();
            for(int i = 0; i< axial_mats.Count;i++)
            {
                data_axial.Add((byte[,])axial_mats[i].GetData());
            }
            var data_sagital = new List<Mat>();

            for (int k = 0; k < data_axial[0].GetLength(1); k++)
            {
                var data_sagital_slice = new byte[data_axial[0].GetLength(0), data_axial.Count];
                for (int i = 0; i < axial_mats.Count; i++)
                {
                    for (int j = 0; j < data_axial[0].GetLength(0); j++)
                    {
                        data_sagital_slice[j, i] = data_axial[i][j, k];
                    }
                }

                var mat_data = ByteArrayToMat(data_sagital_slice);
                if(size_xy_to_z>0)
                {
                    CvInvoke.Resize(mat_data, mat_data, new Size((int)(mat_data.Width * size_xy_to_z), mat_data.Height));
                }
                
                data_sagital.Add(mat_data);

                //data_sagital.Add(ByteArrayToMat(data_sagital_slice));
            }


            var data_coronal = new List<Mat>();

            for (int k = 0; k < data_axial[0].GetLength(0); k++)
            {
                var data_coronal_slice = new byte[data_axial[0].GetLength(1), data_axial.Count];
                for (int i = 0; i < axial_mats.Count; i++)
                {
                    for (int j = 0; j < data_axial[0].GetLength(1); j++)
                    {
                        data_coronal_slice[j, i] = data_axial[i][k, j];
                    }
                }
                var mat_data = ByteArrayToMat(data_coronal_slice);
                if(size_xy_to_z>0) CvInvoke.Resize(mat_data, mat_data, new Size((int)(mat_data.Width * size_xy_to_z), mat_data.Height));
                data_coronal.Add(mat_data);
            }

            //CvInvoke.Imshow("mat_test", mat_test);
            return new List<Mat>[] { data_coronal , data_sagital }.ToList();
        }
        public static Mat ByteArrayToMat(byte[,] data)
        {
            int height = data.GetLength(0);
            int width = data.GetLength(1);
            int totalBytes = height * width;

            // 1. Преобразуем двумерный массив в одномерный
            byte[] flat = new byte[totalBytes];
            Buffer.BlockCopy(data, 0, flat, 0, totalBytes);

            // 2. Создаём Mat нужного размера и типа (8-бит, 1 канал)
            Mat mat = new Mat(height, width, DepthType.Cv8U, 1);

            // 3. Копируем данные в Mat
            Marshal.Copy(flat, 0, mat.DataPointer, totalBytes);

            return mat;
        }
        public static Mat LoadDicomAndConvertToMat(string dicomFilePath)
        {
            var dicomImage = new DicomImage(dicomFilePath);
            var iImage = dicomImage.RenderImage();
            using (var bitmap = iImage.AsClonedBitmap())
            {
                using (var imgEmgu = bitmap.ToImage<Gray, byte>())
                {
                    return imgEmgu.Mat.Clone();
                }
            }
        }

        private static double DotProduct(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        private static double[] CrossProduct(double[] a, double[] b) => new double[]
        {
        a[1]*b[2] - a[2]*b[1],
        a[2]*b[0] - a[0]*b[2],
        a[0]*b[1] - a[1]*b[0]
        };
    }
    class DicomProcess
    {
       // FellowOakDicom.
        static public void load_dicom(string filePath)
        {

           /* new DicomSetupBuilder()
    .RegisterServices(s => s.AddFellowOakDicom().AddImageManager<WinFormsImageManager>())
    .Build();*/

            // try
            {
                // 1. Синхронная загрузка DICOM-файла
                var dicomFile = DicomFile.Open(filePath);

                // 2. Чтение метаданных (тегов)
                string patientId = dicomFile.Dataset.GetString(DicomTag.PatientID);
                string patientName = dicomFile.Dataset.GetString(DicomTag.PatientName);
                string studyDate = dicomFile.Dataset.GetString(DicomTag.StudyDate);

                dicomFile.Dataset.TryGetValues<double>(DicomTag.ImagePositionPatient, out double[] ipp);
                Console.WriteLine("pos "+ipp[0] + " " + ipp[1] + " " + ipp[2] + " ");

                if (dicomFile.Dataset.Contains(DicomTag.PixelSpacing))
                {
                    var pixelSpacing = dicomFile.Dataset.GetValues<double>(DicomTag.PixelSpacing);
                    var pixelSpacingX = pixelSpacing[0];
                    var pixelSpacingY = (pixelSpacing.Length > 1) ? pixelSpacing[1] : pixelSpacing[0];
                    Console.WriteLine("Spacing: " + pixelSpacingX + " " + pixelSpacingY);
                }

                //Console.WriteLine($"Пациент: {patientName} (ID: {patientId})");
                //Console.WriteLine($"Дата исследования: {studyDate}   ");

                // 3. Доступ к пиксельным данным (изображению)
                var image = new DicomImage(dicomFile.Dataset);


                var bitmap = ConvertDicomToBitmap(image);

                var mat = LoadDicomAndConvertToMat(filePath);


                CvInvoke.Imshow("dicom", mat);
                //Console.WriteLine("asd");

                // Далее полученный фрейм (image.RenderImage()) можно конвертировать в Bitmap или сохранить как PNG
            }
           // catch (Exception ex)
            {
               // Console.WriteLine($"Ошибка при загрузке файла: {ex.Message}");
            }
        }
        /// <summary>
        /// воксельная модель byte[x, y, z] с одинаковым шагом по всем осям (шаг пикселя pix_xy).
        /// z_koef = pix_z / pix_xy (CtSliceFull.axial_koef): срезы передискретизируются по z линейной интерполяцией,
        /// иначе при шаге срезов, отличном от пикселя, модель сжата или растянута по z
        /// (сетка, регистрация и поиск маркера считают координату как индекс * pix_xy по всем осям).
        /// </summary>
        public static byte[,,] compVoxelModel(List<Mat> cts, double z_koef = 1)
        {
            return compVoxelModel(cts, null, z_koef);
        }

        /// <summary>
        /// то же с обрезкой: ps[0], ps[1] - диапазоны x, y в пикселях, ps[2] - диапазон z в вокселях после передискретизации
        /// (как у слайдера rangeSliderH2_limits_model_d: от 0 до число срезов * axial_koef). Верхняя граница не включается.
        /// </summary>
        public static byte[,,] compVoxelModel(List<Mat> cts, Point[] ps, double z_koef = 1)
        {
            if (cts == null || cts.Count == 0) return null;
            if (z_koef <= 0 || double.IsNaN(z_koef) || double.IsInfinity(z_koef)) z_koef = 1;
            bool resample = Math.Abs(z_koef - 1) > 1e-3;

            var data_axial = new List<byte[,]>();
            for (int i = 0; i < cts.Count; i++)
            {
                data_axial.Add((byte[,])cts[i].GetData());
            }
            int nSl = data_axial.Count;
            int W = data_axial[0].GetLength(1);
            int H = data_axial[0].GetLength(0);
            int nzIso = resample ? Math.Max(1, (int)Math.Round(nSl * z_koef)) : nSl;

            int x_min = 0, x_max = W, y_min = 0, y_max = H, z_min = 0, z_max = nzIso;
            if (ps != null)
            {
                x_min = ps[0].X; x_max = ps[0].Y;
                y_min = ps[1].X; y_max = ps[1].Y;
                z_min = ps[2].X; z_max = ps[2].Y;
                if (x_min < 0 || x_max > W || x_max - x_min < 1) { Console.WriteLine("x_min, x_max, W: " + x_min + " " + x_max + " " + W); return null; }
                if (y_min < 0 || y_max > H || y_max - y_min < 1) { Console.WriteLine("y_min, y_max, H: " + y_min + " " + y_max + " " + H); return null; }
                if (z_min < 0 || z_max > nzIso || z_max - z_min < 1) { Console.WriteLine("z_min, z_max, nz: " + z_min + " " + z_max + " " + nzIso); return null; }
            }
            int x_dim = x_max - x_min, y_dim = y_max - y_min, z_dim = z_max - z_min;

            var voxel_model = new byte[x_dim, y_dim, z_dim];
            Parallel.For(0, z_dim, zi =>
            {
                double zs = resample ? (zi + z_min) / z_koef : zi + z_min;
                int z0 = Math.Min((int)Math.Floor(zs), nSl - 1);
                int z1 = Math.Min(z0 + 1, nSl - 1);
                double w = Math.Max(0, Math.Min(1, zs - z0));
                var a = data_axial[z0];
                var b = data_axial[z1];
                for (int y = 0; y < y_dim; y++)
                {
                    for (int x = 0; x < x_dim; x++)
                    {
                        if (w < 1e-6) voxel_model[x, y, zi] = a[y + y_min, x + x_min];
                        else voxel_model[x, y, zi] = (byte)((1 - w) * a[y + y_min, x + x_min] + w * b[y + y_min, x + x_min] + 0.5);
                    }
                }
            });
            data_axial = null;
            GC.Collect();
            return voxel_model;
        }
        static public Mat filter_bone_ct(Mat mat, int bin_lvl, int gauss_size,int intern = 0)
        {
            var cur_mat = mat.Clone();
            var orig = mat.Clone();
            CvInvoke.CvtColor(orig, orig, ColorConversion.Gray2Bgr);

            CvInvoke.GaussianBlur(cur_mat, cur_mat, new Size(gauss_size, gauss_size), -1);
            CvInvoke.Threshold(cur_mat, cur_mat, bin_lvl, 255, ThresholdType.Binary);

            if(intern == 1) return cur_mat;

            Mat zeroChannel = Mat.Zeros(cur_mat.Size.Height, cur_mat.Size.Width, DepthType.Cv8U, 1);

            // Формируем массив каналов в порядке BGR
            VectorOfMat channels = new VectorOfMat();
            channels.Push(cur_mat);                     // Канал Blue
            channels.Push(cur_mat);              // Канал Green
            channels.Push(zeroChannel);                // Канал Red

            // Выполняем слияние
            Mat result = new Mat();
            CvInvoke.Merge(channels, result);


            return 0.7 * orig + 0.3 * result;
        }

        static public Mat[] filter_bone_cts(List<CtSliceInfo> cts, int bin_lvl, int gauss_size)
        {
            var mats = new List<Mat>();
            for (int i = 0; i < cts.Count; i++)
            {
                mats.Add(filter_bone_ct(cts[i].Image,bin_lvl,gauss_size,1));
            }
            return mats.ToArray();
        }

        static public Bitmap ConvertDicomToBitmap(DicomImage dicomImage)
        {
            // Load the DICOM file
            // Render the image frame (0 is the first frame)
            IImage renderedImage = dicomImage.RenderImage(0);
           
            // Clone into a System.Drawing.Bitmap instance to manage memory cleanly
            Bitmap bitmapImage = renderedImage.As<Bitmap>();
            return bitmapImage;
            
        }

        public static Mat LoadDicomAndConvertToMat(string dicomFilePath)
        {
            var dicomImage = new DicomImage(dicomFilePath);
            var iImage = dicomImage.RenderImage();
            using (var bitmap = iImage.AsClonedBitmap())
            {
                using (var imgEmgu = bitmap.ToImage<Gray, byte>())
                {
                    return imgEmgu.Mat.Clone();
                }
            }
        }



    }
}

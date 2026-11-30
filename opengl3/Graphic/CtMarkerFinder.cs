using Emgu.CV;
using Emgu.CV.CvEnum;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;

namespace opengl3
{
    /// <summary>
    /// Поиск сфер маркера в объёме КТ и поза маркера в системе модели.
    ///
    /// 1. Объём сглаживается средним 3x3x3 (против шума) и бинаризуется по порогу.
    /// 2. Карта расстояний до границы: центр сферы радиуса R - локальный максимум, где расстояние около R.
    ///    Так сферы находятся и тогда, когда они срослись со стойками и рамкой.
    /// 3. По точкам поверхности вокруг кандидата подгоняется сфера известного радиуса. Точки снаружи сферы
    ///    (стойка, место крепления) отбрасываются, поэтому центр не тянет к стойке.
    ///    Сфера принимается, если поверхность покрыта точками почти во всех направлениях (CoverageMin).
    /// 4. Найденные центры сопоставляются с эталонными точками инструмента по попарным расстояниям,
    ///    поза находится совмещением по методу Кабша.
    ///
    /// Объём - byte[x, y, z] (как NavigModel.orig_model), координаты вокселя: индекс * pix,
    /// затем переводятся в систему модели матрицей idx_to_model (NavigModel.M_self).
    /// </summary>
    public static class CtMarkerFinder
    {
        /// <summary>радиус сфер, мм</summary>
        public static double SphereRadius = 8.0;
        /// <summary>порог яркости (0..255) после сглаживания: выше - материал</summary>
        public static int Threshold = 128;
        /// <summary>сглаживание 3x3x3 перед порогом (нужно для настоящей КТ с шумом)</summary>
        public static bool Smooth = true;
        /// <summary>доля направлений, в которых найдена поверхность сферы (0..1): меньше - не сфера</summary>
        public static double CoverageMin = 0.8;
        /// <summary>допуск попарных расстояний при сопоставлении с инструментом, мм</summary>
        public static double MatchTolMm = 1.5;

        public class Sphere
        {
            public Point3d_GL center;   // в системе модели, мм
            public double rms;          // СКО отклонения поверхности от сферы, мм
            public double coverage;     // покрытие поверхности, 0..1
            public int points;
            public override string ToString()
            {
                return Math.Round(center.x, 3) + " " + Math.Round(center.y, 3) + " " + Math.Round(center.z, 3)
                    + "; rms " + Math.Round(rms, 3) + "; покрытие " + Math.Round(coverage, 2);
            }
        }

        public class Result
        {
            public List<Sphere> spheres = new List<Sphere>();
            /// <summary>для каждой эталонной точки инструмента - индекс найденной сферы</summary>
            public int[] order;
            /// <summary>маркер в системе модели: эталонные (локальные) точки инструмента -> модель</summary>
            public Matrix<double> marker_in_model;
            /// <summary>СКО совмещения эталона с найденными центрами, мм</summary>
            public double rms_mm = -1;
            public string error;
        }

        /// <summary>эталонные точки инструмента ind из tools_navig.json (как их хранит NavigSysVision)</summary>
        public static double[][] LoadToolPoints(string json_path, int ind)
        {
            var root = JObject.Parse(File.ReadAllText(json_path));
            var tools = root["tools"] as JArray;
            if (tools == null) return null;
            foreach (var t in tools)
            {
                if ((int)t["ind"] != ind) continue;
                var pts = t["points"] as JArray;
                if (pts == null) return null;
                var res = new double[pts.Count][];
                for (int i = 0; i < pts.Count; i++)
                {
                    var p = (JArray)pts[i];
                    res[i] = new[] { (double)p[0], (double)p[1], (double)p[2] };
                }
                return res;
            }
            return null;
        }

        /// <summary>найти сферы и маркер (эталонные точки ref_points - в системе инструмента)</summary>
        public static Result FindMarker(byte[,,] vol, double pix, Matrix<double> idx_to_model, double[][] ref_points)
        {
            var res = new Result();
            if (vol == null) { res.error = "нет объёма КТ"; return res; }
            if (ref_points == null || ref_points.Length < 3) { res.error = "нет эталонных точек инструмента (нужно не меньше 3)"; return res; }

            var t0 = DateTime.Now;
            res.spheres = FindSpheres(vol, pix, idx_to_model);
            Console.WriteLine("CtMarkerFinder: сфер найдено " + res.spheres.Count + " за " + Math.Round((DateTime.Now - t0).TotalSeconds, 1) + " с");
            for (int i = 0; i < res.spheres.Count; i++) Console.WriteLine("  сфера " + i + ": " + res.spheres[i]);
            if (res.spheres.Count < ref_points.Length)
            {
                res.error = "найдено сфер " + res.spheres.Count + ", а у инструмента точек " + ref_points.Length;
                return res;
            }
            return MatchSpheres(res.spheres, ref_points);
        }

        /// <summary>
        /// сопоставить уже найденные сферы с эталонными точками (точки инструмента или центры сфер из CAD)
        /// и найти матрицу "эталон -> модель"
        /// </summary>
        public static Result MatchSpheres(List<Sphere> spheres, double[][] ref_points)
        {
            var res = new Result();
            res.spheres = spheres;
            if (spheres == null || ref_points == null || spheres.Count < ref_points.Length || ref_points.Length < 3)
            {
                res.error = "сфер мало для сопоставления";
                return res;
            }
            int n = ref_points.Length;
            var found = new double[res.spheres.Count][];
            for (int i = 0; i < found.Length; i++) found[i] = new[] { res.spheres[i].center.x, res.spheres[i].center.y, res.spheres[i].center.z };

            int[] best = null;
            double best_rms = double.MaxValue;
            Matrix<double> best_M = null;
            var assign = new List<int>();
            Action rec = null;
            rec = () =>
            {
                int k = assign.Count;
                if (k == n)
                {
                    var B = new double[n][];
                    for (int i = 0; i < n; i++) B[i] = found[assign[i]];
                    double rms;
                    var M = Kabsch(ref_points, B, out rms);
                    if (M != null && rms < best_rms) { best_rms = rms; best = assign.ToArray(); best_M = M; }
                    return;
                }
                for (int j = 0; j < found.Length; j++)
                {
                    if (assign.Contains(j)) continue;
                    bool ok = true;
                    for (int i = 0; i < k && ok; i++)
                    {
                        if (Math.Abs(Dist(found[j], found[assign[i]]) - Dist(ref_points[k], ref_points[i])) > MatchTolMm) ok = false;
                    }
                    if (!ok) continue;
                    assign.Add(j);
                    rec();
                    assign.RemoveAt(assign.Count - 1);
                }
            };
            rec();

            if (best == null)
            {
                res.error = "среди найденных сфер нет набора с расстояниями инструмента (допуск " + MatchTolMm + " мм)";
                return res;
            }
            res.order = best;
            res.marker_in_model = best_M;
            res.rms_mm = best_rms;
            Console.WriteLine("CtMarkerFinder: маркер найден, точки инструмента -> сферы " + string.Join(",", best)
                + "; СКО совмещения " + Math.Round(best_rms, 3) + " мм");
            return res;
        }

        // ---------- поиск сфер ----------
        public static List<Sphere> FindSpheres(byte[,,] vol, double pix, Matrix<double> idx_to_model)
        {
            int nx = vol.GetLength(0), ny = vol.GetLength(1), nz = vol.GetLength(2);
            double R = SphereRadius;
            var mask = BuildMask(vol, nx, ny, nz);
            var dt = DistanceTransform(mask, nx, ny, nz);   // расстояние до фона, вокселей

            // кандидаты: локальные максимумы расстояния около R
            double lo = 0.75 * R / pix, hi = 1.25 * R / pix;
            var cand = new List<int>();
            for (int z = 1; z < nz - 1; z++)
                for (int y = 1; y < ny - 1; y++)
                    for (int x = 1; x < nx - 1; x++)
                    {
                        int i = x + nx * (y + ny * z);
                        float d = dt[i];
                        if (d < lo || d > hi) continue;
                        bool isMax = true;
                        for (int dz = -1; dz <= 1 && isMax; dz++)
                            for (int dy = -1; dy <= 1 && isMax; dy++)
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    if (dt[i + dx + nx * (dy + ny * dz)] > d + 1e-6f) { isMax = false; break; }
                                }
                        if (isMax) cand.Add(i);
                    }
            cand.Sort((a, b) => dt[b].CompareTo(dt[a]));

            var accepted = new List<int[]>();
            foreach (var i in cand)
            {
                int x = i % nx, y = (i / nx) % ny, z = i / (nx * ny);
                bool near = false;
                foreach (var a in accepted)
                {
                    double ddx = (x - a[0]) * pix, ddy = (y - a[1]) * pix, ddz = (z - a[2]) * pix;
                    if (ddx * ddx + ddy * ddy + ddz * ddz <= R * R) { near = true; break; }
                }
                if (!near) accepted.Add(new[] { x, y, z });
            }

            var dirs = Fibonacci(200);
            double cosLim = Math.Cos(12 * Math.PI / 180);
            var spheres = new List<Sphere>();
            foreach (var c in accepted)
            {
                var P = SurfacePoints(mask, nx, ny, nz, c, pix, R);
                var cc = new[] { c[0] * pix, c[1] * pix, c[2] * pix };
                bool ok = true;
                for (int it = 0; it < 20 && ok; it++)
                {
                    // сначала широкая полоса, затем только точки на сфере и чуть внутри: стойка снаружи не учитывается
                    double bandLo = it < 4 ? -1.5 : -1.0, bandHi = it < 4 ? 1.5 : 0.3 * pix;
                    ok = GaussNewtonStep(P, cc, R, bandLo, bandHi);
                }
                if (!ok) continue;

                // покрытие и СКО по итоговым точкам
                var covered = new bool[dirs.Length];
                double s2 = 0;
                int nin = 0;
                foreach (var p in P)
                {
                    double vx = p[0] - cc[0], vy = p[1] - cc[1], vz = p[2] - cc[2];
                    double d = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                    double r = d - R;
                    if (r <= -1.0 || r >= 0.3 * pix || d < 1e-9) continue;
                    s2 += r * r;
                    nin++;
                    vx /= d; vy /= d; vz /= d;
                    for (int k = 0; k < dirs.Length; k++)
                    {
                        if (!covered[k] && dirs[k][0] * vx + dirs[k][1] * vy + dirs[k][2] * vz > cosLim) covered[k] = true;
                    }
                }
                int nc = 0;
                foreach (var b in covered) if (b) nc++;
                double coverage = (double)nc / dirs.Length;
                if (nin < 50 || coverage < CoverageMin) continue;

                spheres.Add(new Sphere
                {
                    center = Transform(idx_to_model, cc),
                    rms = Math.Sqrt(s2 / nin),
                    coverage = coverage,
                    points = nin
                });
            }
            return spheres;
        }

        /// <summary>маска материала (сглаживание 3x3x3 - сумма по осям в short)</summary>
        static bool[] BuildMask(byte[,,] vol, int nx, int ny, int nz)
        {
            int n = nx * ny * nz;
            var mask = new bool[n];
            if (!Smooth)
            {
                for (int z = 0; z < nz; z++)
                    for (int y = 0; y < ny; y++)
                        for (int x = 0; x < nx; x++)
                            mask[x + nx * (y + ny * z)] = vol[x, y, z] >= Threshold;
                return mask;
            }
            var a = new short[n];
            var b = new short[n];
            for (int z = 0; z < nz; z++)
                for (int y = 0; y < ny; y++)
                    for (int x = 0; x < nx; x++)
                    {
                        int s = vol[x, y, z];
                        if (x > 0) s += vol[x - 1, y, z]; else s += vol[x, y, z];
                        if (x < nx - 1) s += vol[x + 1, y, z]; else s += vol[x, y, z];
                        a[x + nx * (y + ny * z)] = (short)s;
                    }
            for (int z = 0; z < nz; z++)
                for (int y = 0; y < ny; y++)
                    for (int x = 0; x < nx; x++)
                    {
                        int i = x + nx * (y + ny * z);
                        int s = a[i] + (y > 0 ? a[i - nx] : a[i]) + (y < ny - 1 ? a[i + nx] : a[i]);
                        b[i] = (short)s;
                    }
            int plane = nx * ny;
            int thr = Threshold * 27;
            for (int z = 0; z < nz; z++)
                for (int i0 = 0; i0 < plane; i0++)
                {
                    int i = i0 + plane * z;
                    int s = b[i] + (z > 0 ? b[i - plane] : b[i]) + (z < nz - 1 ? b[i + plane] : b[i]);
                    mask[i] = s >= thr;
                }
            return mask;
        }

        /// <summary>точное евклидово расстояние от вокселей материала до ближайшего вокселя фона (Felzenszwalb-Huttenlocher), в вокселях</summary>
        static float[] DistanceTransform(bool[] mask, int nx, int ny, int nz)
        {
            const double BIG = 1e12;   // "нет фона"; конечное, чтобы обойтись без особых случаев
            int n = nx * ny * nz;
            var f = new double[n];
            for (int i = 0; i < n; i++) f[i] = mask[i] ? BIG : 0.0;
            int maxLen = Math.Max(nx, Math.Max(ny, nz));
            var buf = new double[maxLen];
            var outb = new double[maxLen];
            var v = new int[maxLen];
            var zb = new double[maxLen + 1];

            for (int z = 0; z < nz; z++)
                for (int y = 0; y < ny; y++)
                {
                    int off = nx * (y + ny * z);
                    for (int x = 0; x < nx; x++) buf[x] = f[off + x];
                    Dt1d(buf, nx, outb, v, zb);
                    for (int x = 0; x < nx; x++) f[off + x] = outb[x];
                }
            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                {
                    int off = x + nx * ny * z;
                    for (int y = 0; y < ny; y++) buf[y] = f[off + nx * y];
                    Dt1d(buf, ny, outb, v, zb);
                    for (int y = 0; y < ny; y++) f[off + nx * y] = outb[y];
                }
            int plane = nx * ny;
            var res = new float[n];
            for (int i0 = 0; i0 < plane; i0++)
            {
                for (int z = 0; z < nz; z++) buf[z] = f[i0 + plane * z];
                Dt1d(buf, nz, outb, v, zb);
                for (int z = 0; z < nz; z++) res[i0 + plane * z] = outb[z] >= BIG * 0.5 ? float.MaxValue : (float)Math.Sqrt(outb[z]);
            }
            return res;
        }

        /// <summary>одномерное преобразование: d[q] = min_p ((q-p)^2 + f[p]) (нижняя огибающая парабол)</summary>
        static void Dt1d(double[] f, int n, double[] d, int[] v, double[] z)
        {
            int k = 0;
            v[0] = 0;
            z[0] = double.NegativeInfinity;
            z[1] = double.PositiveInfinity;
            for (int q = 1; q < n; q++)
            {
                double s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                while (s <= z[k])
                {
                    k--;
                    s = ((f[q] + (double)q * q) - (f[v[k]] + (double)v[k] * v[k])) / (2.0 * q - 2.0 * v[k]);
                }
                k++;
                v[k] = q;
                z[k] = s;
                z[k + 1] = double.PositiveInfinity;
            }
            k = 0;
            for (int q = 0; q < n; q++)
            {
                while (z[k + 1] < q) k++;
                double dq = q - v[k];
                d[q] = dq * dq + f[v[k]];
            }
        }

        /// <summary>точки поверхности материала (середины граней между вокселем материала и фона) в кубе вокруг кандидата, мм</summary>
        static List<double[]> SurfacePoints(bool[] mask, int nx, int ny, int nz, int[] c, double pix, double R)
        {
            int rad = (int)Math.Ceiling((R + 2.5) / pix);
            int x0 = Math.Max(c[0] - rad, 0), x1 = Math.Min(c[0] + rad, nx - 1);
            int y0 = Math.Max(c[1] - rad, 0), y1 = Math.Min(c[1] + rad, ny - 1);
            int z0 = Math.Max(c[2] - rad, 0), z1 = Math.Min(c[2] + rad, nz - 1);
            var pts = new List<double[]>();
            for (int z = z0; z <= z1; z++)
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        int i = x + nx * (y + ny * z);
                        if (!mask[i]) continue;
                        if (x > x0 && !mask[i - 1]) pts.Add(new[] { (x - 0.5) * pix, y * pix, z * pix });
                        if (x < x1 && !mask[i + 1]) pts.Add(new[] { (x + 0.5) * pix, y * pix, z * pix });
                        if (y > y0 && !mask[i - nx]) pts.Add(new[] { x * pix, (y - 0.5) * pix, z * pix });
                        if (y < y1 && !mask[i + nx]) pts.Add(new[] { x * pix, (y + 0.5) * pix, z * pix });
                        if (z > z0 && !mask[i - nx * ny]) pts.Add(new[] { x * pix, y * pix, (z - 0.5) * pix });
                        if (z < z1 && !mask[i + nx * ny]) pts.Add(new[] { x * pix, y * pix, (z + 0.5) * pix });
                    }
            return pts;
        }

        /// <summary>шаг подгонки центра сферы известного радиуса по точкам в полосе невязки [lo, hi]</summary>
        static bool GaussNewtonStep(List<double[]> P, double[] c, double R, double lo, double hi)
        {
            var A = new double[3, 3];
            var g = new double[3];
            int m = 0;
            foreach (var p in P)
            {
                double vx = p[0] - c[0], vy = p[1] - c[1], vz = p[2] - c[2];
                double d = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                if (d < 1e-9) continue;
                double r = d - R;
                if (r <= lo || r >= hi) continue;
                // производная невязки по центру: -(p - c)/d
                double jx = -vx / d, jy = -vy / d, jz = -vz / d;
                A[0, 0] += jx * jx; A[0, 1] += jx * jy; A[0, 2] += jx * jz;
                A[1, 1] += jy * jy; A[1, 2] += jy * jz; A[2, 2] += jz * jz;
                g[0] -= jx * r; g[1] -= jy * r; g[2] -= jz * r;
                m++;
            }
            if (m < 50) return false;
            A[1, 0] = A[0, 1]; A[2, 0] = A[0, 2]; A[2, 1] = A[1, 2];
            var s = Solve3(A, g);
            if (s == null) return false;
            c[0] += s[0]; c[1] += s[1]; c[2] += s[2];
            return true;
        }

        static double[] Solve3(double[,] A, double[] b)
        {
            double det = A[0, 0] * (A[1, 1] * A[2, 2] - A[1, 2] * A[2, 1])
                       - A[0, 1] * (A[1, 0] * A[2, 2] - A[1, 2] * A[2, 0])
                       + A[0, 2] * (A[1, 0] * A[2, 1] - A[1, 1] * A[2, 0]);
            if (Math.Abs(det) < 1e-12) return null;
            var x = new double[3];
            for (int k = 0; k < 3; k++)
            {
                var M = (double[,])A.Clone();
                for (int r = 0; r < 3; r++) M[r, k] = b[r];
                x[k] = (M[0, 0] * (M[1, 1] * M[2, 2] - M[1, 2] * M[2, 1])
                      - M[0, 1] * (M[1, 0] * M[2, 2] - M[1, 2] * M[2, 0])
                      + M[0, 2] * (M[1, 0] * M[2, 1] - M[1, 1] * M[2, 0])) / det;
            }
            return x;
        }

        static double[][] Fibonacci(int n)
        {
            var d = new double[n][];
            double golden = Math.PI * (1 + Math.Sqrt(5));
            for (int i = 0; i < n; i++)
            {
                double t = (i + 0.5) / n;
                double phi = Math.Acos(1 - 2 * t), th = golden * (i + 0.5);
                d[i] = new[] { Math.Cos(th) * Math.Sin(phi), Math.Sin(th) * Math.Sin(phi), Math.Cos(phi) };
            }
            return d;
        }

        // ---------- совмещение ----------
        /// <summary>матрица 4x4, переводящая точки A в точки B (Кабш); rms - СКО остатков, мм</summary>
        public static Matrix<double> Kabsch(double[][] A, double[][] B, out double rms)
        {
            rms = -1;
            int n = A.Length;
            var ca = new double[3];
            var cb = new double[3];
            for (int k = 0; k < n; k++)
                for (int j = 0; j < 3; j++) { ca[j] += A[k][j] / n; cb[j] += B[k][j] / n; }
            var H = new Matrix<double>(3, 3);
            for (int k = 0; k < n; k++)
                for (int r = 0; r < 3; r++)
                    for (int c = 0; c < 3; c++) H[r, c] += (A[k][r] - ca[r]) * (B[k][c] - cb[c]);
            var S = new Matrix<double>(3, 1);
            var U = new Matrix<double>(3, 3);
            var Vt = new Matrix<double>(3, 3);
            CvInvoke.SVDecomp(H, S, U, Vt, SvdFlag.Default);
            var Rm = Vt.Transpose() * U.Transpose();
            if (CvInvoke.Determinant(Rm) < 0)   // защита от зеркального решения
            {
                for (int c = 0; c < 3; c++) Vt[2, c] *= -1;
                Rm = Vt.Transpose() * U.Transpose();
            }
            var M = new Matrix<double>(4, 4);
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 3; c++) M[r, c] = Rm[r, c];
                M[r, 3] = cb[r] - (Rm[r, 0] * ca[0] + Rm[r, 1] * ca[1] + Rm[r, 2] * ca[2]);
            }
            M[3, 3] = 1;
            double s = 0;
            for (int k = 0; k < n; k++)
            {
                for (int r = 0; r < 3; r++)
                {
                    double p = M[r, 0] * A[k][0] + M[r, 1] * A[k][1] + M[r, 2] * A[k][2] + M[r, 3];
                    s += (p - B[k][r]) * (p - B[k][r]);
                }
            }
            rms = Math.Sqrt(s / n);
            return M;
        }

        static double Dist(double[] a, double[] b)
        {
            double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        static Point3d_GL Transform(Matrix<double> M, double[] p)
        {
            if (M == null) return new Point3d_GL(p[0], p[1], p[2]);
            return new Point3d_GL(
                M[0, 0] * p[0] + M[0, 1] * p[1] + M[0, 2] * p[2] + M[0, 3],
                M[1, 0] * p[0] + M[1, 1] * p[1] + M[1, 2] * p[2] + M[1, 3],
                M[2, 0] * p[0] + M[2, 1] * p[1] + M[2, 2] * p[2] + M[2, 3]);
        }
    }
}

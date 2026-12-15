using Emgu.CV;
using Emgu.CV.CvEnum;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace opengl3
{
    /// <summary>
    /// Поиск сфер маркера в объёме КТ и поза маркера в системе модели.
    ///
    /// 1. Кандидаты - преобразование Хафа на грубой сетке (объём усредняется блоками, чтобы влезть в память):
    ///    каждый воксель с заметным перепадом яркости голосует за точки на расстоянии RadiusMin..RadiusMax
    ///    в сторону роста яркости. Внешняя поверхность сферы голосует в её центр - и у сплошной сферы,
    ///    и у полой оболочки, и у оболочки с отверстием или стойкой.
    /// 2. В полном разрешении вокруг кандидата берутся точки поверхности материала, и подгоняется сфера
    ///    (центр и радиус). Учитываются только точки ВНЕШНЕЙ поверхности (фон снаружи от центра), поэтому
    ///    внутренняя стенка полой сферы и винт внутри не мешают; точки снаружи сферы (стойка, крепление) отбрасываются.
    ///    Сфера принимается, если поверхность покрыта точками почти во всех направлениях (CoverageMin).
    /// 3. Найденные центры сопоставляются с эталонными точками инструмента по попарным расстояниям,
    ///    поза находится совмещением по методу Кабша.
    ///
    /// Объём - byte[x, y, z] с одинаковым шагом pix по всем осям (NavigModel.orig_model после передискретизации по z),
    /// координаты вокселя: индекс * pix, затем переводятся в систему модели матрицей idx_to_model (NavigModel.M_self).
    /// Полноразмерных вспомогательных массивов нет: память - грубая сетка (до CoarseVoxelsMax вокселей, 3 байта на воксель).
    /// </summary>
    public static class CtMarkerFinder
    {
        /// <summary>радиус сфер, мм; 0 - искать любые сферы в диапазоне RadiusMin..RadiusMax (на КТ могут быть маркеры с разными сферами)</summary>
        public static double SphereRadius = 6;
        /// <summary>диапазон радиусов при SphereRadius = 0, мм</summary>
        public static double RadiusMin = 4.0;
        public static double RadiusMax = 12.0;
        /// <summary>
        /// порог яркости вокселя (0..255): выше - материал. Тонкая пластиковая оболочка полой сферы на КТ
        /// намного слабее металла, поэтому порог низкий (при окне КТ 30/400 значение 64 - около -70 HU)
        /// </summary>
        public static int Threshold = 64;
        /// <summary>минимальный перепад яркости (на воксель грубой сетки), с которого воксель голосует за центр</summary>
        public static double GradMin = 20;
        /// <summary>минимум голосов у кандидата</summary>
        public static int VoteMin = 15;
        /// <summary>сколько лучших кандидатов проверять подгонкой сферы</summary>
        public static int MaxCandidates = 800;
        /// <summary>предел размера грубой сетки, вокселей (определяет шаг усреднения)</summary>
        public static long CoarseVoxelsMax = 64000000;
        /// <summary>доля направлений, в которых найдена поверхность сферы (0..1): меньше - не сфера</summary>
        public static double CoverageMin = 0.75;
        /// <summary>допуск попарных расстояний при сопоставлении с инструментом, мм</summary>
        public static double MatchTolMm = 1.5;

        public class Sphere
        {
            public Point3d_GL center;   // в системе модели, мм
            public double radius;       // подогнанный радиус, мм
            public double rms;          // СКО отклонения поверхности от сферы, мм
            public double coverage;     // покрытие поверхности, 0..1
            public int points;
            public override string ToString()
            {
                return Math.Round(center.x, 3) + " " + Math.Round(center.y, 3) + " " + Math.Round(center.z, 3)
                    + "; R " + Math.Round(radius, 2) + "; rms " + Math.Round(rms, 3) + "; покрытие " + Math.Round(coverage, 2);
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
            /// <summary>предупреждение: например, расстояния инструмента подходят к нескольким наборам сфер</summary>
            public string warning;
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
            var setRms = new Dictionary<string, double>();   // лучшее СКО для каждого набора сфер (без учёта порядка)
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
                    if (M == null) return;
                    if (rms < best_rms) { best_rms = rms; best = assign.ToArray(); best_M = M; }
                    var key = SetKey(assign);
                    double prev;
                    if (!setRms.TryGetValue(key, out prev) || rms < prev) setRms[key] = rms;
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
            // другой набор сфер с теми же расстояниями (одинаковые рамки на КТ): выбор может быть неверным
            var bestKey = SetKey(new List<int>(best));
            double other = double.MaxValue;
            foreach (var kv in setRms) if (kv.Key != bestKey && kv.Value < other) other = kv.Value;
            if (other < double.MaxValue)
            {
                res.warning = "расстояния инструмента подходят и к другому набору сфер (СКО " + Math.Round(other, 3)
                    + " мм против " + Math.Round(best_rms, 3) + " мм): на КТ несколько одинаковых рамок. "
                    + "Задайте CtMarkerFinder.SphereRadius (радиус сфер нужного маркера), чтобы отсечь остальные";
                Console.WriteLine("CtMarkerFinder: " + res.warning);
            }
            Console.WriteLine("CtMarkerFinder: маркер найден, точки инструмента -> сферы " + string.Join(",", best)
                + "; СКО совмещения " + Math.Round(best_rms, 3) + " мм");
            return res;
        }

        // ---------- поиск сфер ----------
        public static List<Sphere> FindSpheres(byte[,,] vol, double pix, Matrix<double> idx_to_model)
        {
            int nx = vol.GetLength(0), ny = vol.GetLength(1), nz = vol.GetLength(2);
            double rMin = RadiusMin, rMax = RadiusMax;
            if (SphereRadius > 0) { rMin = 0.8 * SphereRadius; rMax = 1.2 * SphereRadius; }

            var t0 = DateTime.Now;
            var cand = HoughCandidates(vol, nx, ny, nz, pix, rMin, rMax);
            Console.WriteLine("CtMarkerFinder: кандидатов " + cand.Count + " за " + Math.Round((DateTime.Now - t0).TotalSeconds, 1) + " с");

            var dirs = Fibonacci(200);
            var fits = new Sphere[cand.Count];
            var fitCenters = new double[cand.Count][];
            Parallel.For(0, cand.Count, k =>
            {
                double[] cc;
                var sp = FitSphere(vol, nx, ny, nz, pix, cand[k], rMin, rMax, dirs, out cc);
                if (sp != null) { fits[k] = sp; fitCenters[k] = cc; }
            });

            // одна сфера могла найтись из нескольких кандидатов: оставляем лучшую по покрытию
            var idx = new List<int>();
            for (int k = 0; k < fits.Length; k++) if (fits[k] != null) idx.Add(k);
            idx.Sort((a, b) => fits[b].coverage.CompareTo(fits[a].coverage));
            var spheres = new List<Sphere>();
            var kept = new List<int>();
            foreach (var k in idx)
            {
                bool dup = false;
                foreach (var j in kept)
                {
                    if (Dist(fitCenters[k], fitCenters[j]) < Math.Min(fits[k].radius, fits[j].radius)) { dup = true; break; }
                }
                if (dup) continue;
                kept.Add(k);
                var sp = fits[k];
                sp.center = Transform(idx_to_model, fitCenters[k]);
                spheres.Add(sp);
            }
            return spheres;
        }

        /// <summary>
        /// кандидаты в центры сфер (мм, в индексах объёма * pix): голосование Хафа на грубой сетке.
        /// Воксель с перепадом яркости голосует вдоль направления роста яркости на расстояниях rMin..rMax.
        /// </summary>
        static List<double[]> HoughCandidates(byte[,,] vol, int nx, int ny, int nz, double pix, double rMin, double rMax)
        {
            // шаг грубой сетки: чтобы сетка влезла в CoarseVoxelsMax
            int f = 1;
            while ((long)(nx / f) * (ny / f) * (nz / f) > CoarseVoxelsMax) f++;
            int cx = nx / f, cy = ny / f, cz = nz / f;
            var res = new List<double[]>();
            if (cx < 3 || cy < 3 || cz < 3) return res;
            int plane = cx * cy;
            int f3 = f * f * f;

            // усреднение блоками f x f x f
            var c = new byte[(long)plane * cz];
            Parallel.For(0, cz, z =>
            {
                for (int y = 0; y < cy; y++)
                    for (int x = 0; x < cx; x++)
                    {
                        int s = 0;
                        for (int dz = 0; dz < f; dz++)
                            for (int dy = 0; dy < f; dy++)
                                for (int dx = 0; dx < f; dx++)
                                    s += vol[x * f + dx, y * f + dy, z * f + dz];
                        c[x + cx * (y + cy * z)] = (byte)((s + f3 / 2) / f3);
                    }
            });

            // голосование
            var acc = new ushort[c.Length];
            double cv = f * pix;
            double r0 = rMin / cv, r1 = rMax / cv;
            double g2min = GradMin * GradMin;
            for (int z = 1; z < cz - 1; z++)
                for (int y = 1; y < cy - 1; y++)
                    for (int x = 1; x < cx - 1; x++)
                    {
                        int i = x + cx * (y + cy * z);
                        double gx = 0.5 * (c[i + 1] - c[i - 1]);
                        double gy = 0.5 * (c[i + cx] - c[i - cx]);
                        double gz = 0.5 * (c[i + plane] - c[i - plane]);
                        double g2 = gx * gx + gy * gy + gz * gz;
                        if (g2 < g2min) continue;
                        double g = Math.Sqrt(g2);
                        double ux = gx / g, uy = gy / g, uz = gz / g;
                        for (double r = r0; r <= r1 + 1e-9; r += 0.5)
                        {
                            int qx = (int)Math.Round(x + ux * r), qy = (int)Math.Round(y + uy * r), qz = (int)Math.Round(z + uz * r);
                            if (qx < 0 || qy < 0 || qz < 0 || qx >= cx || qy >= cy || qz >= cz) continue;
                            int q = qx + cx * (qy + cy * qz);
                            if (acc[q] < ushort.MaxValue) acc[q]++;
                        }
                    }
            c = null;

            // локальные максимумы
            var peaks = new List<int>();
            for (int z = 1; z < cz - 1; z++)
                for (int y = 1; y < cy - 1; y++)
                    for (int x = 1; x < cx - 1; x++)
                    {
                        int i = x + cx * (y + cy * z);
                        int a = acc[i];
                        if (a < VoteMin) continue;
                        bool isMax = true;
                        for (int dz = -1; dz <= 1 && isMax; dz++)
                            for (int dy = -1; dy <= 1 && isMax; dy++)
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    if (acc[i + dx + cx * (dy + cy * dz)] > a) { isMax = false; break; }
                                }
                        if (isMax) peaks.Add(i);
                    }
            peaks.Sort((a, b) => acc[b].CompareTo(acc[a]));

            // подавление соседей ближе rMin, не больше MaxCandidates
            double rr = rMin * rMin;
            foreach (var i in peaks)
            {
                int x = i % cx, y = (i / cx) % cy, z = i / plane;
                var p = new[] { ((x + 0.5) * f - 0.5) * pix, ((y + 0.5) * f - 0.5) * pix, ((z + 0.5) * f - 0.5) * pix };
                bool near = false;
                foreach (var q in res)
                {
                    double dx = p[0] - q[0], dy = p[1] - q[1], dz = p[2] - q[2];
                    if (dx * dx + dy * dy + dz * dz < rr) { near = true; break; }
                }
                if (near) continue;
                res.Add(p);
                if (res.Count >= MaxCandidates) break;
            }
            return res;
        }

        /// <summary>
        /// подгонка сферы (центр и радиус) по точкам внешней поверхности вокруг кандидата c0 (мм).
        /// cc - центр в мм (индекс * pix); null, если сферы нет
        /// </summary>
        static Sphere FitSphere(byte[,,] vol, int nx, int ny, int nz, double pix, double[] c0, double rMin, double rMax, double[][] dirs, out double[] cc)
        {
            cc = null;
            int thr = Threshold;
            int rad = (int)Math.Ceiling((rMax + 3) / pix);
            int ix = (int)Math.Round(c0[0] / pix), iy = (int)Math.Round(c0[1] / pix), iz = (int)Math.Round(c0[2] / pix);
            int x0 = Math.Max(ix - rad, 0), x1 = Math.Min(ix + rad, nx - 1);
            int y0 = Math.Max(iy - rad, 0), y1 = Math.Min(iy + rad, ny - 1);
            int z0 = Math.Max(iz - rad, 0), z1 = Math.Min(iz + rad, nz - 1);

            // точки поверхности: середины граней между вокселем материала и фона; нормаль - от материала к фону
            var P = new List<double[]>();
            var N = new List<int>();   // ось * 2 + (1, если нормаль в +)
            for (int z = z0; z <= z1; z++)
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        if (vol[x, y, z] < thr) continue;
                        if (x > x0 && vol[x - 1, y, z] < thr) { P.Add(new[] { (x - 0.5) * pix, y * pix, z * pix }); N.Add(0); }
                        if (x < x1 && vol[x + 1, y, z] < thr) { P.Add(new[] { (x + 0.5) * pix, y * pix, z * pix }); N.Add(1); }
                        if (y > y0 && vol[x, y - 1, z] < thr) { P.Add(new[] { x * pix, (y - 0.5) * pix, z * pix }); N.Add(2); }
                        if (y < y1 && vol[x, y + 1, z] < thr) { P.Add(new[] { x * pix, (y + 0.5) * pix, z * pix }); N.Add(3); }
                        if (z > z0 && vol[x, y, z - 1] < thr) { P.Add(new[] { x * pix, y * pix, (z - 0.5) * pix }); N.Add(4); }
                        if (z < z1 && vol[x, y, z + 1] < thr) { P.Add(new[] { x * pix, y * pix, (z + 0.5) * pix }); N.Add(5); }
                    }
            if (P.Count < 30) return null;

            // начальный радиус: гистограмма расстояний точек внешней поверхности (с поправкой на площадь)
            double hLo = rMin - 1, bin = 0.5;
            int nb = (int)Math.Floor((rMax + 1 - hLo) / bin);
            var hist = new double[nb];
            for (int k = 0; k < P.Count; k++)
            {
                double vx = P[k][0] - c0[0], vy = P[k][1] - c0[1], vz = P[k][2] - c0[2];
                if (!Outer(N[k], vx, vy, vz)) continue;
                double d = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                int b = (int)Math.Floor((d - hLo) / bin);
                if (b >= 0 && b < nb) hist[b] += 1;
            }
            int bBest = 0;
            for (int b = 0; b < nb; b++)
            {
                double r = hLo + (b + 0.5) * bin;
                hist[b] /= r * r;
                if (hist[b] > hist[bBest]) bBest = b;
            }
            double R = hLo + (bBest + 0.5) * bin;
            var c = new[] { c0[0], c0[1], c0[2] };
            double hiB = 0.35 * pix;

            // Гаусс-Ньютон по центру и радиусу: сначала широкая полоса, затем только точки на сфере и чуть внутри
            var A = new double[4, 4];
            var g = new double[4];
            for (int it = 0; it < 25; it++)
            {
                double bl, bh;
                if (it < 5) { bl = -2.0; bh = 2.0; }
                else if (it < 10) { bl = -1.5; bh = 1.5; }
                else { bl = -1.0; bh = hiB; }
                Array.Clear(A, 0, 16);
                Array.Clear(g, 0, 4);
                int m = 0;
                for (int k = 0; k < P.Count; k++)
                {
                    double vx = P[k][0] - c[0], vy = P[k][1] - c[1], vz = P[k][2] - c[2];
                    if (!Outer(N[k], vx, vy, vz)) continue;
                    double d = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                    if (d < 1e-9) continue;
                    double r = d - R;
                    if (r <= bl || r >= bh) continue;
                    var J = new[] { -vx / d, -vy / d, -vz / d, -1.0 };
                    for (int a = 0; a < 4; a++)
                    {
                        for (int b = a; b < 4; b++) A[a, b] += J[a] * J[b];
                        g[a] -= J[a] * r;
                    }
                    m++;
                }
                if (m < 30) return null;
                for (int a = 0; a < 4; a++) for (int b = 0; b < a; b++) A[a, b] = A[b, a];
                var s = SolveN(A, g, 4);
                if (s == null) return null;
                c[0] += s[0]; c[1] += s[1]; c[2] += s[2]; R += s[3];
                if (R < 0.8 * rMin || R > 1.2 * rMax || Dist(c, c0) > rMax) return null;
                if (it >= 10 && Math.Abs(s[0]) + Math.Abs(s[1]) + Math.Abs(s[2]) + Math.Abs(s[3]) < 1e-5) break;
            }
            if (R < rMin || R > rMax) return null;

            // покрытие и СКО по итоговым точкам
            double cosLim = Math.Cos(12 * Math.PI / 180);
            var covered = new bool[dirs.Length];
            double s2 = 0;
            int nin = 0;
            for (int k = 0; k < P.Count; k++)
            {
                double vx = P[k][0] - c[0], vy = P[k][1] - c[1], vz = P[k][2] - c[2];
                if (!Outer(N[k], vx, vy, vz)) continue;
                double d = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                double r = d - R;
                if (r <= -1.0 || r >= hiB || d < 1e-9) continue;
                s2 += r * r;
                nin++;
                vx /= d; vy /= d; vz /= d;
                for (int q = 0; q < dirs.Length; q++)
                {
                    if (!covered[q] && dirs[q][0] * vx + dirs[q][1] * vy + dirs[q][2] * vz > cosLim) covered[q] = true;
                }
            }
            int nc = 0;
            foreach (var b in covered) if (b) nc++;
            double coverage = (double)nc / dirs.Length;
            if (nin < 30 || coverage < CoverageMin) return null;

            cc = c;
            return new Sphere { radius = R, rms = Math.Sqrt(s2 / nin), coverage = coverage, points = nin };
        }

        /// <summary>точка внешней поверхности: фон (нормаль) смотрит от центра, а не к нему</summary>
        static bool Outer(int n, double vx, double vy, double vz)
        {
            double v = n < 2 ? vx : (n < 4 ? vy : vz);
            return (n & 1) == 1 ? v > 0 : v < 0;
        }

        /// <summary>решение системы n x n методом Гаусса с выбором главного элемента</summary>
        static double[] SolveN(double[,] A0, double[] b0, int n)
        {
            var A = (double[,])A0.Clone();
            var b = (double[])b0.Clone();
            for (int col = 0; col < n; col++)
            {
                int piv = col;
                for (int r = col + 1; r < n; r++) if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
                if (Math.Abs(A[piv, col]) < 1e-12) return null;
                if (piv != col)
                {
                    for (int k = 0; k < n; k++) { var t = A[col, k]; A[col, k] = A[piv, k]; A[piv, k] = t; }
                    var tb = b[col]; b[col] = b[piv]; b[piv] = tb;
                }
                for (int r = col + 1; r < n; r++)
                {
                    double fct = A[r, col] / A[col, col];
                    for (int k = col; k < n; k++) A[r, k] -= fct * A[col, k];
                    b[r] -= fct * b[col];
                }
            }
            var x = new double[n];
            for (int r = n - 1; r >= 0; r--)
            {
                double s = b[r];
                for (int k = r + 1; k < n; k++) s -= A[r, k] * x[k];
                x[r] = s / A[r, r];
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

        static string SetKey(List<int> a)
        {
            var c = new List<int>(a);
            c.Sort();
            return string.Join(",", c);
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

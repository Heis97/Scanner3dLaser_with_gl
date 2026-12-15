using System;
using System.Collections.Generic;
using System.Text;

namespace opengl3
{
    /// <summary>
    /// Уточнение регистрации КТ по поверхности, ощупанной навигационным указателем.
    ///
    /// Зачем: регистрация по маркеру на КТ (registr_model_by_ct_marker) верна, только если маркер не сдвинулся
    /// относительно пациента после КТ. Указателем ощупывается кость (или кожа), точки переводятся в систему модели
    /// по текущей регистрации и совмещаются с поверхностью из той же КТ (ICP "точка - плоскость").
    /// Найденная поправка C (в системе модели) применяется к регистрации:  matrix_tcp' = matrix_tcp * inv(C).
    ///
    /// Поверхность: граничные воксели объёма (значение >= порога, хотя бы один из 6 соседей < порога),
    /// положение уточняется внутри вокселя по градиенту (линейная интерполяция до порога), нормаль - против
    /// градиента (наружу). Облако прореживается сеткой SampleMm. Ближайшая точка - через хеш-сетку.
    ///
    /// ICP: невязка точки = n·(C·p - s) - r_tip, где s - ближайшая точка поверхности, n - её нормаль,
    /// r_tip - радиус шарика на конце указателя (центр шарика отстоит от поверхности на r_tip).
    /// Гаусс-Ньютон по 6 параметрам (поворот вокруг центра точек и сдвиг), веса Хьюбера против выбросов,
    /// максимальная дистанция соответствия уменьшается по ходу. Если точки лежат на почти плоском или
    /// цилиндрическом участке, часть движений не определяется - это видно по собственным числам и выводится
    /// предупреждением; слабые направления удерживаются около нуля небольшим демпфированием.
    ///
    /// Также: калибровка кончика указателя вращением вокруг неподвижной точки (Pivot).
    /// Класс не зависит от Emgu: матрицы 4x4 - double[4,4], точки - double[3].
    /// </summary>
    public class SurfaceRegistration
    {
        // ---------------- параметры ----------------
        /// <summary>шаг прореживания облака поверхности, мм</summary>
        public static double SampleMm = 0.7;
        /// <summary>порог Хьюбера, мм: невязки больше получают меньший вес</summary>
        public static double HuberMm = 0.5;
        /// <summary>расписание наибольшей дистанции соответствия по итерациям, мм</summary>
        public static double[] MaxDistScheduleMm = { 8, 5, 3, 2 };
        /// <summary>итераций на каждой ступени расписания</summary>
        public static int ItersPerStage = 15;
        /// <summary>плечо для приведения поворота к мм (поворот на 1 рад ~ сдвиг на LeverMm), мм</summary>
        public static double LeverMm = 50;
        /// <summary>демпфирование (доля от наибольшего собственного числа)</summary>
        public static double Damping = 1e-6;
        /// <summary>ожидаемая погрешность поправки по какому-либо направлению, выше которой выводится предупреждение, мм</summary>
        public static double WeakStdMm = 0.4;

        // ---------------- облако поверхности ----------------
        public double[][] P;   // точки поверхности, система модели, мм
        public double[][] N;   // нормали наружу
        public int Threshold;
        readonly Dictionary<long, List<int>> grid = new Dictionary<long, List<int>>();
        double cell = 2.0;

        public int Count => P == null ? 0 : P.Length;

        static long Key(int ix, int iy, int iz) => ((long)(ix + 1048576) * 2097152L + (iy + 1048576)) * 2097152L + (iz + 1048576);

        /// <summary>
        /// Облако поверхности из объёма vol[x, y, z]: координаты вокселя - индекс * pix, затем idx_to_model
        /// (как в CtMarkerFinder и NavigModel.M_self). null - поверхности нет (err - причина).
        /// roi - область в индексах {x0, x1, y0, y1, z0, z1} (включительно), null - весь объём.
        /// </summary>
        public static SurfaceRegistration Build(byte[,,] vol, double pix, double[,] idx_to_model, int threshold, out string err, int[] roi = null)
        {
            err = null;
            if (vol == null) { err = "нет объёма КТ"; return null; }
            int nx = vol.GetLength(0), ny = vol.GetLength(1), nz = vol.GetLength(2);
            if (roi == null) roi = new[] { 0, nx - 1, 0, ny - 1, 0, nz - 1 };
            int x0 = Math.Max(1, roi[0]), x1 = Math.Min(nx - 2, roi[1]);
            int y0 = Math.Max(1, roi[2]), y1 = Math.Min(ny - 2, roi[3]);
            int z0 = Math.Max(1, roi[4]), z1 = Math.Min(nz - 2, roi[5]);
            if (x1 < x0 || y1 < y0 || z1 < z0) { err = "область поиска поверхности вне объёма КТ"; return null; }
            var pts = new List<double[]>();
            var nrm = new List<double[]>();
            var taken = new HashSet<long>();
            double samp = Math.Max(pix, SampleMm);
            var M = idx_to_model ?? Eye();
            // массив byte[x, y, z] лежит в памяти с z подряд: внутренний цикл по z, параллельно по x
            var cand = new List<double[]>[x1 - x0 + 1];
            System.Threading.Tasks.Parallel.For(x0, x1 + 1, x =>
            {
                List<double[]> loc = null;
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        int v = vol[x, y, z];
                        if (v < threshold) continue;
                        if (vol[x, y, z - 1] >= threshold && vol[x, y, z + 1] >= threshold && vol[x, y - 1, z] >= threshold &&
                            vol[x, y + 1, z] >= threshold && vol[x - 1, y, z] >= threshold && vol[x + 1, y, z] >= threshold) continue;
                        // градиент (на мм), направлен внутрь материала
                        double gx = (vol[x + 1, y, z] - vol[x - 1, y, z]) / (2 * pix);
                        double gy = (vol[x, y + 1, z] - vol[x, y - 1, z]) / (2 * pix);
                        double gz = (vol[x, y, z + 1] - vol[x, y, z - 1]) / (2 * pix);
                        double g = Math.Sqrt(gx * gx + gy * gy + gz * gz);
                        if (g < 1e-9) continue;
                        double ox = -gx / g, oy = -gy / g, oz = -gz / g;   // наружу
                        double t = (v - threshold) / g;                     // до порога наружу, мм
                        if (t > pix) t = pix;
                        if (loc == null) loc = new List<double[]>();
                        loc.Add(new[] { x * pix + ox * t, y * pix + oy * t, z * pix + oz * t, ox, oy, oz });
                    }
                cand[x - x0] = loc;
            });
            foreach (var loc in cand)
            {
                if (loc == null) continue;
                foreach (var c in loc)
                {
                    long k = Key((int)Math.Floor(c[0] / samp), (int)Math.Floor(c[1] / samp), (int)Math.Floor(c[2] / samp));
                    if (!taken.Add(k)) continue;
                    pts.Add(new[] {
                        M[0, 0] * c[0] + M[0, 1] * c[1] + M[0, 2] * c[2] + M[0, 3],
                        M[1, 0] * c[0] + M[1, 1] * c[1] + M[1, 2] * c[2] + M[1, 3],
                        M[2, 0] * c[0] + M[2, 1] * c[1] + M[2, 2] * c[2] + M[2, 3] });
                    nrm.Add(new[] {
                        M[0, 0] * c[3] + M[0, 1] * c[4] + M[0, 2] * c[5],
                        M[1, 0] * c[3] + M[1, 1] * c[4] + M[1, 2] * c[5],
                        M[2, 0] * c[3] + M[2, 1] * c[4] + M[2, 2] * c[5] });
                }
            }
            if (pts.Count < 100) { err = "на КТ почти нет поверхности с порогом " + threshold + " (точек " + pts.Count + ")"; return null; }
            var sr = new SurfaceRegistration { P = pts.ToArray(), N = nrm.ToArray(), Threshold = threshold };
            sr.BuildGrid(2.0);
            return sr;
        }

        /// <summary>
        /// область индексов объёма, покрывающая точки модели pts с запасом margin_mm (для Build).
        /// null - точек нет.
        /// </summary>
        public static int[] RoiForPoints(List<double[]> pts, double pix, double[,] idx_to_model, double margin_mm)
        {
            if (pts == null || pts.Count == 0) return null;
            var inv = InvRigid(idx_to_model ?? Eye());
            double[] lo = { double.MaxValue, double.MaxValue, double.MaxValue }, hi = { double.MinValue, double.MinValue, double.MinValue };
            foreach (var p in pts)
            {
                var q = Apply(inv, p);
                for (int i = 0; i < 3; i++) { lo[i] = Math.Min(lo[i], q[i]); hi[i] = Math.Max(hi[i], q[i]); }
            }
            var r = new int[6];
            for (int i = 0; i < 3; i++)
            {
                r[2 * i] = (int)Math.Floor((lo[i] - margin_mm) / pix);
                r[2 * i + 1] = (int)Math.Ceiling((hi[i] + margin_mm) / pix);
            }
            return r;
        }

        /// <summary>облако из готовых точек и нормалей (для проверок)</summary>
        public static SurfaceRegistration FromPoints(double[][] p, double[][] n)
        {
            var sr = new SurfaceRegistration { P = p, N = n };
            sr.BuildGrid(2.0);
            return sr;
        }

        void BuildGrid(double c)
        {
            cell = c;
            grid.Clear();
            for (int i = 0; i < P.Length; i++)
            {
                long k = Key((int)Math.Floor(P[i][0] / cell), (int)Math.Floor(P[i][1] / cell), (int)Math.Floor(P[i][2] / cell));
                if (!grid.TryGetValue(k, out var l)) { l = new List<int>(); grid[k] = l; }
                l.Add(i);
            }
        }

        /// <summary>ближайшая точка поверхности не дальше max_dist; -1 - нет</summary>
        public int Nearest(double[] p, double max_dist, out double dist)
        {
            dist = double.MaxValue;
            int best = -1;
            int r = (int)Math.Ceiling(max_dist / cell);
            int cx = (int)Math.Floor(p[0] / cell), cy = (int)Math.Floor(p[1] / cell), cz = (int)Math.Floor(p[2] / cell);
            double best2 = max_dist * max_dist;
            for (int dz = -r; dz <= r; dz++)
                for (int dy = -r; dy <= r; dy++)
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (!grid.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out var l)) continue;
                        foreach (var i in l)
                        {
                            double ex = P[i][0] - p[0], ey = P[i][1] - p[1], ez = P[i][2] - p[2];
                            double d2 = ex * ex + ey * ey + ez * ez;
                            if (d2 < best2) { best2 = d2; best = i; }
                        }
                    }
            if (best >= 0) dist = Math.Sqrt(best2);
            return best;
        }

        /// <summary>
        /// расстояние от точки до поверхности со знаком (+ снаружи) по нормали ближайшей точки, мм.
        /// NaN - поверхности нет ближе max_dist.
        /// </summary>
        public double SignedDistance(double[] p, double max_dist = 20)
        {
            int i = Nearest(p, max_dist, out _);
            if (i < 0) return double.NaN;
            return N[i][0] * (p[0] - P[i][0]) + N[i][1] * (p[1] - P[i][1]) + N[i][2] * (p[2] - P[i][2]);
        }

        // ================= ICP =================
        public class Result
        {
            /// <summary>поправка в системе модели: точка указателя p (по старой регистрации) -> C·p (верная)</summary>
            public double[,] C;
            public double rms_before, rms_after, max_after, median_after;
            public int n_total, n_used;
            /// <summary>величина поправки: сдвиг центра точек, мм, и поворот, град</summary>
            public double shift_mm, rot_deg;
            /// <summary>собственные числа (по возрастанию), нормированные на наибольшее</summary>
            public double[] eig_ratio;
            public string warning;
            public string eig_text;
            /// <summary>ожидаемая погрешность поправки по 6 направлениям (от слабого к сильному), мм</summary>
            public double[] dir_std_mm;
            public string error;
            public double[] residuals;   // по точкам после поправки, мм (NaN - нет поверхности рядом)
            public override string ToString()
            {
                if (error != null) return "ошибка: " + error;
                var s = "точек " + n_used + " из " + n_total + "; СКО до " + rms_before.ToString("0.00") + " мм, после " + rms_after.ToString("0.00") +
                        " мм (медиана " + median_after.ToString("0.00") + ", макс " + max_after.ToString("0.00") + ")\n" +
                        "поправка: сдвиг " + shift_mm.ToString("0.00") + " мм, поворот " + rot_deg.ToString("0.00") + " град";
                if (warning != null) s += "\nВНИМАНИЕ: " + warning;
                return s;
            }
        }

        /// <summary>невязки точек относительно поверхности (с учётом радиуса кончика), мм; NaN - поверхности нет ближе max_dist</summary>
        public double[] Residuals(List<double[]> pts, double[,] C, double tip_radius, double max_dist)
        {
            var r = new double[pts.Count];
            for (int k = 0; k < pts.Count; k++)
            {
                var q = Apply(C, pts[k]);
                double d = SignedDistance(q, max_dist);
                r[k] = double.IsNaN(d) ? double.NaN : d - tip_radius;
            }
            return r;
        }

        /// <summary>
        /// ICP "точка - плоскость": pts - центры кончика указателя в системе модели (по текущей регистрации),
        /// tip_radius - радиус шарика на конце указателя (0 - острый). Возвращает поправку C.
        /// </summary>
        public Result Refine(List<double[]> pts, double tip_radius)
        {
            var res = new Result { n_total = pts == null ? 0 : pts.Count, C = Eye() };
            if (pts == null || pts.Count < 6) { res.error = "мало точек (нужно хотя бы 6, лучше 30-100 на разных участках)"; return res; }

            var r0 = Residuals(pts, Eye(), tip_radius, MaxDistScheduleMm[0]);
            res.rms_before = Rms(r0, out _);

            // центр вращения - центр точек (так поворот и сдвиг меньше зависят друг от друга)
            double[] c = new double[3];
            foreach (var p in pts) for (int i = 0; i < 3; i++) c[i] += p[i] / pts.Count;

            var C = Eye();
            double[,] H = null;
            foreach (var dmax in MaxDistScheduleMm)
            {
                for (int it = 0; it < ItersPerStage; it++)
                {
                    H = new double[6, 6];
                    var b = new double[6];
                    int used = 0;
                    foreach (var p in pts)
                    {
                        var q = Apply(C, p);
                        int si = Nearest(q, dmax, out _);
                        if (si < 0) continue;
                        var n = N[si];
                        double r = n[0] * (q[0] - P[si][0]) + n[1] * (q[1] - P[si][1]) + n[2] * (q[2] - P[si][2]) - tip_radius;
                        double ar = Math.Abs(r);
                        double w = ar <= HuberMm ? 1 : HuberMm / ar;
                        // производные: поворот w (рад, вокруг c) и сдвиг t: dr = (qc x n)·w + n·t; поворот масштабирован плечом
                        double qx = q[0] - c[0], qy = q[1] - c[1], qz = q[2] - c[2];
                        var J = new[] {
                            (qy * n[2] - qz * n[1]) / LeverMm, (qz * n[0] - qx * n[2]) / LeverMm, (qx * n[1] - qy * n[0]) / LeverMm,
                            n[0], n[1], n[2] };
                        for (int a = 0; a < 6; a++)
                        {
                            b[a] -= w * J[a] * r;
                            for (int d = 0; d < 6; d++) H[a, d] += w * J[a] * J[d];
                        }
                        used++;
                    }
                    if (used < 6) { res.error = "точки далеко от поверхности КТ (ближе " + dmax + " мм - " + used + "): проверьте регистрацию и порог"; return res; }
                    double hmax = 0;
                    for (int a = 0; a < 6; a++) hmax = Math.Max(hmax, H[a, a]);
                    var Hd = (double[,])H.Clone();
                    for (int a = 0; a < 6; a++) Hd[a, a] += Damping * hmax + 1e-12;
                    var x = Solve6(Hd, b);
                    if (x == null) { res.error = "вырожденная система"; return res; }
                    var wv = new[] { x[0] / LeverMm, x[1] / LeverMm, x[2] / LeverMm };
                    var R = ExpR(wv);
                    // C <- T(c + t) * R * T(-c) * C
                    var D = Eye();
                    for (int i = 0; i < 3; i++)
                    {
                        for (int j = 0; j < 3; j++) D[i, j] = R[i, j];
                        D[i, 3] = c[i] + x[3 + i] - (R[i, 0] * c[0] + R[i, 1] * c[1] + R[i, 2] * c[2]);
                    }
                    C = Mul(D, C);
                    double step = Math.Sqrt(x[3] * x[3] + x[4] * x[4] + x[5] * x[5]) + Math.Sqrt(x[0] * x[0] + x[1] * x[1] + x[2] * x[2]);
                    if (step < 1e-4) break;
                }
            }

            res.C = C;
            res.residuals = Residuals(pts, C, tip_radius, MaxDistScheduleMm[MaxDistScheduleMm.Length - 1] + 1);
            res.rms_after = Rms(res.residuals, out res.n_used);
            var abs = new List<double>();
            foreach (var r in res.residuals) if (!double.IsNaN(r)) abs.Add(Math.Abs(r));
            abs.Sort();
            res.max_after = abs.Count > 0 ? abs[abs.Count - 1] : double.NaN;
            res.median_after = abs.Count > 0 ? abs[abs.Count / 2] : double.NaN;
            var cc = Apply(C, c);
            res.shift_mm = Math.Sqrt(Sq(cc[0] - c[0]) + Sq(cc[1] - c[1]) + Sq(cc[2] - c[2]));
            res.rot_deg = AngDeg(C);

            // обусловленность: насколько точно точки задают каждое движение.
            // Погрешность поправки по направлению e ~ СКО невязок / sqrt(собственное число e) (поворот - через плечо LeverMm).
            if (H != null)
            {
                Jacobi(H, out var ev, out var V);
                var idx = new List<int> { 0, 1, 2, 3, 4, 5 };
                idx.Sort((i, j) => ev[i].CompareTo(ev[j]));
                double sigma = Math.Max(res.rms_after, 0.1);
                res.eig_ratio = new double[6];
                res.dir_std_mm = new double[6];
                var weak = new List<string>();
                for (int k = 0; k < 6; k++)
                {
                    int e = idx[k];
                    res.eig_ratio[k] = ev[idx[5]] > 0 ? ev[e] / ev[idx[5]] : 0;
                    res.dir_std_mm[k] = ev[e] > 0 ? sigma / Math.Sqrt(ev[e]) : double.PositiveInfinity;
                    if (res.dir_std_mm[k] <= WeakStdMm) continue;
                    double rot = Math.Sqrt(Sq(V[0, e]) + Sq(V[1, e]) + Sq(V[2, e]));
                    if (rot > 0.7) weak.Add("поворот вокруг оси (" + V[0, e].ToString("0.0") + "; " + V[1, e].ToString("0.0") + "; " + V[2, e].ToString("0.0") + ") ~" + res.dir_std_mm[k].ToString("0.00") + " мм на " + LeverMm + " мм");
                    else weak.Add("сдвиг вдоль (" + V[3, e].ToString("0.0") + "; " + V[4, e].ToString("0.0") + "; " + V[5, e].ToString("0.0") + ") ~" + res.dir_std_mm[k].ToString("0.00") + " мм");
                }
                res.eig_text = "погрешность по направлениям, мм: " + string.Join("; ", Array.ConvertAll(res.dir_std_mm, v => v.ToString("0.00")));
                if (weak.Count > 0)
                    res.warning = "точки плохо задают " + string.Join(", ", weak) +
                                  " - добавьте точки на участках с другой ориентацией поверхности (разные грани, выступы)";
            }
            return res;
        }

        // ================= калибровка кончика указателя =================
        /// <summary>
        /// Калибровка кончика вращением указателя вокруг неподвижной точки (кончик в лунке):
        /// для каждой позы маркера M_i: R_i·tip + p_i = pivot. МНК по всем позам.
        /// tip - кончик в системе маркера указателя, pivot - лунка в системе камер, rms - разброс, мм.
        /// </summary>
        public static bool Pivot(List<double[,]> frames, out double[] tip, out double[] pivot, out double rms)
        {
            tip = null; pivot = null; rms = double.NaN;
            if (frames == null || frames.Count < 10) return false;
            var H = new double[6, 6];
            var b = new double[6];
            foreach (var M in frames)
            {
                for (int r = 0; r < 3; r++)
                {
                    var a = new double[6];
                    for (int j = 0; j < 3; j++) a[j] = M[r, j];
                    a[3 + r] = -1;
                    double y = -M[r, 3];
                    for (int i = 0; i < 6; i++)
                    {
                        b[i] += a[i] * y;
                        for (int j = 0; j < 6; j++) H[i, j] += a[i] * a[j];
                    }
                }
            }
            var x = Solve6(H, b);
            if (x == null) return false;
            tip = new[] { x[0], x[1], x[2] };
            pivot = new[] { x[3], x[4], x[5] };
            double s = 0;
            foreach (var M in frames)
            {
                var q = Apply(M, tip);
                s += Sq(q[0] - pivot[0]) + Sq(q[1] - pivot[1]) + Sq(q[2] - pivot[2]);
            }
            rms = Math.Sqrt(s / frames.Count);
            // разброс поворотов: без наклонов в разные стороны задача вырождена
            Jacobi(H, out var ev, out _);
            double mn = double.MaxValue, mx = 0;
            foreach (var e in ev) { mn = Math.Min(mn, e); mx = Math.Max(mx, e); }
            return mx > 0 && mn / mx > 1e-4;
        }

        // ================= математика =================
        public static double[,] Eye()
        {
            var m = new double[4, 4];
            for (int i = 0; i < 4; i++) m[i, i] = 1;
            return m;
        }

        public static double[] Apply(double[,] M, double[] p) => new[] {
            M[0, 0] * p[0] + M[0, 1] * p[1] + M[0, 2] * p[2] + M[0, 3],
            M[1, 0] * p[0] + M[1, 1] * p[1] + M[1, 2] * p[2] + M[1, 3],
            M[2, 0] * p[0] + M[2, 1] * p[1] + M[2, 2] * p[2] + M[2, 3] };

        public static double[,] Mul(double[,] a, double[,] b)
        {
            var r = new double[4, 4];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                {
                    double s = 0;
                    for (int k = 0; k < 4; k++) s += a[i, k] * b[k, j];
                    r[i, j] = s;
                }
            return r;
        }

        public static double[,] InvRigid(double[,] m)
        {
            var r = new double[4, 4];
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++) r[i, j] = m[j, i];
                r[i, 3] = -(m[0, i] * m[0, 3] + m[1, i] * m[1, 3] + m[2, i] * m[2, 3]);
            }
            r[3, 3] = 1;
            return r;
        }

        static double AngDeg(double[,] m)
        {
            double c = (m[0, 0] + m[1, 1] + m[2, 2] - 1) / 2;
            if (c > 1) c = 1; if (c < -1) c = -1;
            return Math.Acos(c) * 180 / Math.PI;
        }

        static double Sq(double x) => x * x;

        static double Rms(double[] r, out int n)
        {
            double s = 0; n = 0;
            foreach (var v in r) if (!double.IsNaN(v)) { s += v * v; n++; }
            return n > 0 ? Math.Sqrt(s / n) : double.NaN;
        }

        static double[,] ExpR(double[] w)
        {
            double a = Math.Sqrt(w[0] * w[0] + w[1] * w[1] + w[2] * w[2]);
            var R = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            if (a < 1e-15) return R;
            double kx = w[0] / a, ky = w[1] / a, kz = w[2] / a, s = Math.Sin(a), c1 = 1 - Math.Cos(a);
            var K = new double[3, 3] { { 0, -kz, ky }, { kz, 0, -kx }, { -ky, kx, 0 } };
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                {
                    double k2 = 0;
                    for (int k = 0; k < 3; k++) k2 += K[i, k] * K[k, j];
                    R[i, j] += s * K[i, j] + c1 * k2;
                }
            return R;
        }

        /// <summary>решение 6x6 методом Гаусса с выбором главного элемента; null - вырождена</summary>
        static double[] Solve6(double[,] A0, double[] b0)
        {
            int n = 6;
            var A = (double[,])A0.Clone();
            var b = (double[])b0.Clone();
            for (int col = 0; col < n; col++)
            {
                int piv = col;
                for (int r = col + 1; r < n; r++) if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
                if (Math.Abs(A[piv, col]) < 1e-15) return null;
                if (piv != col)
                {
                    for (int j = 0; j < n; j++) { var t = A[col, j]; A[col, j] = A[piv, j]; A[piv, j] = t; }
                    var tb = b[col]; b[col] = b[piv]; b[piv] = tb;
                }
                for (int r = 0; r < n; r++)
                {
                    if (r == col) continue;
                    double f = A[r, col] / A[col, col];
                    if (f == 0) continue;
                    for (int j = col; j < n; j++) A[r, j] -= f * A[col, j];
                    b[r] -= f * b[col];
                }
            }
            var x = new double[n];
            for (int i = 0; i < n; i++) x[i] = b[i] / A[i, i];
            return x;
        }

        /// <summary>собственные числа и векторы (столбцы V) симметричной матрицы, метод Якоби</summary>
        static void Jacobi(double[,] A0, out double[] w, out double[,] V)
        {
            int n = A0.GetLength(0);
            var A = (double[,])A0.Clone();
            V = new double[n, n];
            for (int i = 0; i < n; i++) V[i, i] = 1;
            for (int sweep = 0; sweep < 100; sweep++)
            {
                double off = 0;
                for (int p = 0; p < n; p++) for (int q = p + 1; q < n; q++) off += A[p, q] * A[p, q];
                if (off < 1e-30) break;
                for (int p = 0; p < n; p++)
                    for (int q = p + 1; q < n; q++)
                    {
                        if (Math.Abs(A[p, q]) < 1e-300) continue;
                        double theta = (A[q, q] - A[p, p]) / (2 * A[p, q]);
                        double t = theta == 0 ? 1 : Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                        double c = 1 / Math.Sqrt(t * t + 1), sn = t * c;
                        for (int k = 0; k < n; k++) { double akp = A[k, p], akq = A[k, q]; A[k, p] = c * akp - sn * akq; A[k, q] = sn * akp + c * akq; }
                        for (int k = 0; k < n; k++) { double apk = A[p, k], aqk = A[q, k]; A[p, k] = c * apk - sn * aqk; A[q, k] = sn * apk + c * aqk; }
                        for (int k = 0; k < n; k++) { double vkp = V[k, p], vkq = V[k, q]; V[k, p] = c * vkp - sn * vkq; V[k, q] = sn * vkp + c * vkq; }
                    }
            }
            w = new double[n];
            for (int i = 0; i < n; i++) w[i] = A[i, i];
        }

        // ================= самопроверка =================
        /// <summary>знаковое расстояние до синтетического "позвонка" (тело-цилиндр, дуга, отростки), мм</summary>
        static double SynthSdf(double x, double y, double z)
        {
            // тело: цилиндр по Z, радиус 14, высота 24
            double rb = Math.Sqrt(x * x + y * y) - 14, hb = Math.Abs(z) - 12;
            double body = Math.Min(Math.Max(rb, hb), 0) + Math.Sqrt(Sq(Math.Max(rb, 0)) + Sq(Math.Max(hb, 0)));
            double s = body;
            // дуга сзади: брусок
            s = Math.Min(s, Box(x, y + 22, z, 12, 5, 6));
            // остистый отросток (назад-вниз) и поперечные (в стороны)
            s = Math.Min(s, Box(x, y + 34, z - 3, 2.5, 9, 4));
            s = Math.Min(s, Box(x - 18, y + 20, z, 8, 3, 3));
            s = Math.Min(s, Box(x + 18, y + 20, z, 8, 3, 3));
            return s;
        }

        static double Box(double x, double y, double z, double hx, double hy, double hz)
        {
            double dx = Math.Abs(x) - hx, dy = Math.Abs(y) - hy, dz = Math.Abs(z) - hz;
            double outside = Math.Sqrt(Sq(Math.Max(dx, 0)) + Sq(Math.Max(dy, 0)) + Sq(Math.Max(dz, 0)));
            return outside + Math.Min(Math.Max(dx, Math.Max(dy, dz)), 0);
        }

        static double[] SdfGrad(double x, double y, double z)
        {
            double h = 1e-3;
            var g = new[] {
                (SynthSdf(x + h, y, z) - SynthSdf(x - h, y, z)) / (2 * h),
                (SynthSdf(x, y + h, z) - SynthSdf(x, y - h, z)) / (2 * h),
                (SynthSdf(x, y, z + h) - SynthSdf(x, y, z - h)) / (2 * h) };
            double n = Math.Sqrt(g[0] * g[0] + g[1] * g[1] + g[2] * g[2]);
            return new[] { g[0] / n, g[1] / n, g[2] / n };
        }

        /// <summary>
        /// Проверка без КТ и навигации: синтетический позвонок в объёме 0.5 мм, указатель с шариком 1 мм,
        /// регистрация сдвинута на известную величину; ICP должен её найти. Плюс калибровка кончика.
        /// </summary>
        public static string SelfTest(out bool ok)
        {
            var sb = new StringBuilder();
            bool all = true;
            Action<string, bool, string> Check = (name, pass, detail) =>
            {
                sb.AppendLine((pass ? "OK    " : "ОШИБКА ") + name + (detail != null ? " (" + detail + ")" : ""));
                if (!pass) all = false;
            };
            var rnd = new Random(3);
            Func<double> G = () => { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); };

            // объём 120x140x80 при 0.5 мм, модель с центром в 0
            double pix = 0.5;
            int nx = 120, ny = 140, nz = 80;
            var vol = new byte[nx, ny, nz];
            double ox = nx * pix / 2, oy = ny * pix / 2 + 10, oz = nz * pix / 2;
            for (int x = 0; x < nx; x++)
                for (int y = 0; y < ny; y++)
                    for (int z = 0; z < nz; z++)
                    {
                        double s = SynthSdf(x * pix - ox, y * pix - oy, z * pix - oz);
                        double f = 0.5 - s / pix;               // частичный объём на одном вокселе
                        if (f < 0) f = 0; if (f > 1) f = 1;
                        vol[x, y, z] = (byte)(20 + 200 * f + (rnd.NextDouble() - 0.5) * 6);
                    }
            var idx_to_model = Eye();
            idx_to_model[0, 3] = -ox; idx_to_model[1, 3] = -oy; idx_to_model[2, 3] = -oz;
            var t0 = DateTime.Now;
            var sr = Build(vol, pix, idx_to_model, 120, out var err);
            Check("1. поверхность из объёма", sr != null, sr == null ? err : sr.Count + " точек, " + (DateTime.Now - t0).TotalMilliseconds.ToString("0") + " мс");
            if (sr == null) { ok = false; return sb.ToString(); }

            // точность поверхности: расстояния до истинной поверхности
            double se = 0; int ne = 0;
            for (int i = 0; i < sr.Count; i += 7) { se += Sq(SynthSdf(sr.P[i][0], sr.P[i][1], sr.P[i][2])); ne++; }
            double surf_rms = Math.Sqrt(se / ne);
            Check("2. точность поверхности", surf_rms < 0.15, "СКО " + surf_rms.ToString("0.000") + " мм при вокселе " + pix + " мм");

            // точки, ощупанные указателем: доступна задняя и верхняя часть (как при операции)
            double tip_r = 1.0;
            Func<int, bool, List<double[]>> Touch = (count, flat_only) =>
            {
                var list = new List<double[]>();
                int guard = 0;
                while (list.Count < count && guard++ < 200000)
                {
                    double x = (rnd.NextDouble() - 0.5) * 50, y = -10 - rnd.NextDouble() * 35, z = (rnd.NextDouble() - 0.2) * 20;
                    // проекция на поверхность
                    for (int k = 0; k < 20; k++)
                    {
                        double s = SynthSdf(x, y, z);
                        var g = SdfGrad(x, y, z);
                        x -= s * g[0]; y -= s * g[1]; z -= s * g[2];
                    }
                    if (Math.Abs(SynthSdf(x, y, z)) > 0.01) continue;
                    var n = SdfGrad(x, y, z);
                    if (n[2] < -0.3) continue;                  // нижние поверхности недоступны
                    if (flat_only && n[2] < 0.95) continue;     // только верхние плоские грани
                    list.Add(new[] { x + n[0] * tip_r + 0.2 * G(), y + n[1] * tip_r + 0.2 * G(), z + n[2] * tip_r + 0.2 * G() });
                }
                return list;
            };

            // регистрация "съехала": маркер сдвинулся на 2.5 мм и повернулся на 2 град
            var D = Mul(TransRot(1.5, -1.8, 1.0, 1.2, -0.8, 1.3), Eye());
            Func<List<double[]>, List<double[]>> Shift = l => { var o = new List<double[]>(); var Di = InvRigid(D); foreach (var p in l) o.Add(Apply(Di, p)); return o; };
            var truth = Touch(80, false);
            var seen = Shift(truth);   // так их видит навигация по старой регистрации
            var r = sr.Refine(seen, tip_r);
            // проверка на цели внутри тела позвонка (центр тела и точка на 20 мм глубже)
            double e_t = 0;
            foreach (var tp in new[] { new[] { 0.0, 0, 0 }, new[] { 0.0, 10, -5 }, new[] { 0.0, -25, 0 } })
            {
                var seen_t = Apply(InvRigid(D), tp);
                var fixed_t = Apply(r.C, seen_t);
                e_t = Math.Max(e_t, Math.Sqrt(Sq(fixed_t[0] - tp[0]) + Sq(fixed_t[1] - tp[1]) + Sq(fixed_t[2] - tp[2])));
            }
            var before_t = Apply(InvRigid(D), new[] { 0.0, 0, 0 });
            Check("3. сдвиг регистрации 2.5 мм / 2 град найден по 80 точкам", r.error == null && e_t < 0.4,
                  (r.error ?? r.ToString().Replace("\n", "; ")) + "; ошибка на целях " + e_t.ToString("0.00") + " мм (до уточнения " +
                  Math.Sqrt(Sq(before_t[0]) + Sq(before_t[1]) + Sq(before_t[2])).ToString("0.00") + " мм)");

            // только плоский участок: должно быть предупреждение
            var flat = Shift(Touch(40, true));
            var rf = sr.Refine(flat, tip_r);
            Check("4. точки только на плоской грани - предупреждение", rf.warning != null, rf.warning ?? "предупреждения нет");

            // расстояние со знаком
            double sd = sr.SignedDistance(new[] { 0.0, 0, 12 + 2.0 });
            Check("5. расстояние до поверхности со знаком", Math.Abs(sd - 2.0) < 0.2, sd.ToString("0.00") + " мм, ожидалось 2.00");

            // калибровка кончика: наклоны указателя вокруг лунки
            var tip_true = new[] { 8.0, -4.0, 160.0 };
            var piv_true = new[] { 100.0, 50.0, 800.0 };
            var frames = new List<double[,]>();
            for (int k = 0; k < 60; k++)
            {
                var R = TransRot(0, 0, 0, (rnd.NextDouble() - 0.5) * 50, (rnd.NextDouble() - 0.5) * 50, rnd.NextDouble() * 360);
                var rt = Apply(R, tip_true);
                for (int i = 0; i < 3; i++) R[i, 3] = piv_true[i] - rt[i] + 0.1 * G();
                frames.Add(R);
            }
            bool pok = Pivot(frames, out var tip, out var piv, out var prms);
            double et = pok ? Math.Sqrt(Sq(tip[0] - tip_true[0]) + Sq(tip[1] - tip_true[1]) + Sq(tip[2] - tip_true[2])) : double.NaN;
            Check("6. калибровка кончика вращением вокруг лунки", pok && et < 0.3, "ошибка кончика " + et.ToString("0.000") + " мм, разброс " + prms.ToString("0.000") + " мм");

            ok = all;
            sb.AppendLine(all ? "ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ" : "ЕСТЬ ОШИБКИ");
            return sb.ToString();
        }

        /// <summary>поворот Rz*Ry*Rx (градусы) и сдвиг (мм)</summary>
        public static double[,] TransRot(double x, double y, double z, double ax, double ay, double az)
        {
            Func<int, double, double[,]> Rot = (axis, deg) =>
            {
                double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
                var m = Eye();
                int i = (axis + 1) % 3, j = (axis + 2) % 3;
                m[i, i] = c; m[i, j] = -s; m[j, i] = s; m[j, j] = c;
                return m;
            };
            var M = Mul(Mul(Rot(2, az), Rot(1, ay)), Rot(0, ax));
            M[0, 3] = x; M[1, 3] = y; M[2, 3] = z;
            return M;
        }
    }
}

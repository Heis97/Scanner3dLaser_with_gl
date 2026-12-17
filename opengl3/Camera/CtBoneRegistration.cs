using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace opengl3
{
    /// <summary>
    /// Объём КТ в HU по срезам DICOM (пиксели читаются по запросу): геометрия «пиксель - координаты пациента (LPS, мм)».
    /// </summary>
    public class CtVolumeHu
    {
        public double[][] ipp;                // ImagePositionPatient срезов (по порядку вдоль нормали)
        public double[] r, c, n;              // направления столбцов (вдоль строки), строк и нормаль
        public double ps_col, ps_row;         // шаг пикселя вдоль r и вдоль c, мм
        public int rows, cols;
        public double[] zproj;                // положение среза вдоль нормали (возрастает)
        public string patient_position = "";
        public string name = "";
        /// <summary>чтение среза k в HU: [row * cols + col]</summary>
        public Func<int, short[]> slice_reader;

        public int Count => ipp.Length;

        /// <summary>геометрия по срезам: ipp - положения, iop - ориентация (6 чисел)</summary>
        public static CtVolumeHu FromGeometry(double[][] ipp_unsorted, double[] iop, int rows, int cols, double ps_row, double ps_col,
            Func<int, short[]> reader_by_original_index, string patient_position, string name)
        {
            var v = new CtVolumeHu { rows = rows, cols = cols, ps_row = ps_row, ps_col = ps_col, patient_position = (patient_position ?? "").Trim().ToUpper(), name = name };
            v.r = new[] { iop[0], iop[1], iop[2] };
            v.c = new[] { iop[3], iop[4], iop[5] };
            v.n = Cross(v.r, v.c);
            var order = Enumerable.Range(0, ipp_unsorted.Length).OrderBy(i => Dot(ipp_unsorted[i], v.n)).ToArray();
            v.ipp = order.Select(i => ipp_unsorted[i]).ToArray();
            v.zproj = v.ipp.Select(p => Dot(p, v.n)).ToArray();
            v.slice_reader = k => reader_by_original_index(order[k]);
            return v;
        }

        public short[] ReadSlice(int k) { return slice_reader(k); }

        public void PixToLps(double col, double row, int k, double[] P)
        {
            var o = ipp[k];
            for (int a = 0; a < 3; a++) P[a] = o[a] + r[a] * col * ps_col + c[a] * row * ps_row;
        }

        /// <summary>координаты пациента -> (столбец, строка, дробный номер среза)</summary>
        public void LpsToPix(double[] P, out double col, out double row, out double kf)
        {
            double s = Dot(P, n);
            int k;
            if (s <= zproj[0]) { kf = (s - zproj[0]) / Math.Max(1e-6, zproj[Math.Min(1, Count - 1)] - zproj[0]); k = 0; }
            else if (s >= zproj[Count - 1]) { kf = Count - 1 + (s - zproj[Count - 1]) / Math.Max(1e-6, zproj[Count - 1] - zproj[Count - 2]); k = Count - 1; }
            else
            {
                int lo = 0, hi = Count - 1;
                while (hi - lo > 1) { int m = (lo + hi) / 2; if (zproj[m] <= s) lo = m; else hi = m; }
                kf = lo + (s - zproj[lo]) / Math.Max(1e-9, zproj[hi] - zproj[lo]);
                k = lo;
            }
            var o = ipp[k];
            double dx = P[0] - o[0], dy = P[1] - o[1], dz = P[2] - o[2];
            col = (dx * r[0] + dy * r[1] + dz * r[2]) / ps_col;
            row = (dx * c[0] + dy * c[1] + dz * c[2]) / ps_row;
        }

        /// <summary>границы объёма в координатах пациента</summary>
        public void Bounds(double[] mn, double[] mx)
        {
            for (int a = 0; a < 3; a++) { mn[a] = double.MaxValue; mx[a] = double.MinValue; }
            var P = new double[3];
            foreach (int k in new[] { 0, Count - 1 })
                foreach (int ci in new[] { 0, cols - 1 })
                    foreach (int ri in new[] { 0, rows - 1 })
                    {
                        PixToLps(ci, ri, k, P);
                        for (int a = 0; a < 3; a++) { mn[a] = Math.Min(mn[a], P[a]); mx[a] = Math.Max(mx[a], P[a]); }
                    }
        }

        /// <summary>
        /// HU в области, заданной прямоугольником в координатах пациента (mn..mx). step_k - брать каждый step_k-й срез.
        /// </summary>
        public HuBlock ReadBlock(double[] mn, double[] mx, int step_k, Action<string> progress)
        {
            int c0 = int.MaxValue, c1 = int.MinValue, r0 = int.MaxValue, r1 = int.MinValue, k0 = int.MaxValue, k1 = int.MinValue;
            var P = new double[3];
            for (int i = 0; i < 8; i++)
            {
                P[0] = (i & 1) == 0 ? mn[0] : mx[0]; P[1] = (i & 2) == 0 ? mn[1] : mx[1]; P[2] = (i & 4) == 0 ? mn[2] : mx[2];
                LpsToPix(P, out double ci, out double ri, out double kf);
                c0 = Math.Min(c0, (int)Math.Floor(ci)); c1 = Math.Max(c1, (int)Math.Ceiling(ci));
                r0 = Math.Min(r0, (int)Math.Floor(ri)); r1 = Math.Max(r1, (int)Math.Ceiling(ri));
                k0 = Math.Min(k0, (int)Math.Floor(kf)); k1 = Math.Max(k1, (int)Math.Ceiling(kf));
            }
            c0 = Math.Max(0, c0); r0 = Math.Max(0, r0); k0 = Math.Max(0, k0);
            c1 = Math.Min(cols - 1, c1); r1 = Math.Min(rows - 1, r1); k1 = Math.Min(Count - 1, k1);
            if (c1 < c0 || r1 < r0 || k1 < k0) return null;
            var ks = new List<int>();
            for (int k = k0; k <= k1; k += Math.Max(1, step_k)) ks.Add(k);
            var b = new HuBlock { vol = this, c0 = c0, r0 = r0, nc = c1 - c0 + 1, nr = r1 - r0 + 1, ks = ks.ToArray() };
            b.hu = new short[(long)b.nc * b.nr * ks.Count];
            int done = 0;
            string first_err = null;
            Parallel.For(0, ks.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, i =>
            {
                try
                {
                    var s = ReadSlice(ks[i]);
                    long off = (long)i * b.nc * b.nr;
                    for (int y = 0; y < b.nr; y++)
                        Array.Copy(s, (r0 + y) * cols + c0, b.hu, off + (long)y * b.nc, b.nc);
                }
                catch (Exception ex) { if (first_err == null) first_err = ex.Message; }
                int d = System.Threading.Interlocked.Increment(ref done);
                if (progress != null && d % 100 == 0) progress(name + ": прочитано " + d + " из " + ks.Count + " срезов");
            });
            if (first_err != null) throw new Exception("чтение срезов " + name + ": " + first_err);
            return b;
        }

        public static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        public static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
    }

    /// <summary>прямоугольная область КТ в HU (срезы ks, пиксели c0.., r0..)</summary>
    public class HuBlock
    {
        public CtVolumeHu vol;
        public int c0, r0, nc, nr;
        public int[] ks;
        public short[] hu;

        /// <summary>HU в точке (координаты пациента), трилинейно; вне области - -1000. Срезы блока должны идти подряд.</summary>
        public double Sample(double[] P)
        {
            vol.LpsToPix(P, out double cc, out double rr, out double kf);
            double fx = cc - c0, fy = rr - r0, fz = kf - ks[0];
            int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy), iz = (int)Math.Floor(fz);
            if (ix < 0 || iy < 0 || iz < 0 || ix >= nc - 1 || iy >= nr - 1 || iz >= ks.Length - 1) return -1000;
            double ax = fx - ix, ay = fy - iy, az = fz - iz;
            long sxy = (long)nc * nr, i0 = iz * sxy + (long)iy * nc + ix;
            double v00 = hu[i0] * (1 - ax) + hu[i0 + 1] * ax, v10 = hu[i0 + nc] * (1 - ax) + hu[i0 + nc + 1] * ax;
            double v01 = hu[i0 + sxy] * (1 - ax) + hu[i0 + sxy + 1] * ax, v11 = hu[i0 + sxy + nc] * (1 - ax) + hu[i0 + sxy + nc + 1] * ax;
            return (v00 * (1 - ay) + v10 * ay) * (1 - az) + (v01 * (1 - ay) + v11 * ay) * az;
        }

        /// <summary>воксели внутри прямоугольника: координаты и HU (все значения, не только кость)</summary>
        public void Voxels(double[] mn, double[] mx, List<double[]> pos, List<double> val)
        {
            var P = new double[3];
            for (int i = 0; i < ks.Length; i++)
            {
                long off = (long)i * nc * nr;
                for (int y = 0; y < nr; y++)
                    for (int x = 0; x < nc; x++)
                    {
                        vol.PixToLps(c0 + x, r0 + y, ks[i], P);
                        if (P[0] < mn[0] || P[1] < mn[1] || P[2] < mn[2] || P[0] > mx[0] || P[1] > mx[1] || P[2] > mx[2]) continue;
                        pos.Add(new[] { P[0], P[1], P[2] });
                        val.Add(hu[off + (long)y * nc + x]);
                    }
            }
        }

        /// <summary>точки (координаты пациента) с HU в [lo, hi) внутри прямоугольника mn..mx; stride - шаг по пикселям</summary>
        public List<double[]> Points(double[] mn, double[] mx, short lo, short hi, int stride)
        {
            var res = new List<double[]>();
            var P = new double[3];
            stride = Math.Max(1, stride);
            for (int i = 0; i < ks.Length; i += stride)
            {
                long off = (long)i * nc * nr;
                for (int y = 0; y < nr; y += stride)
                    for (int x = 0; x < nc; x += stride)
                    {
                        short v = hu[off + (long)y * nc + x];
                        if (v < lo || v >= hi) continue;
                        vol.PixToLps(c0 + x, r0 + y, ks[i], P);
                        if (P[0] < mn[0] || P[1] < mn[1] || P[2] < mn[2] || P[0] > mx[0] || P[1] > mx[1] || P[2] > mx[2]) continue;
                        res.Add(new[] { P[0], P[1], P[2] });
                    }
            }
            return res;
        }
    }

    /// <summary>поиск ближайшей точки по сетке ячеек (ищется только в пределах размера ячейки)</summary>
    public class GridNN
    {
        readonly double h;
        readonly double[][] pts;
        readonly Dictionary<long, int[]> cells = new Dictionary<long, int[]>();

        public GridNN(List<double[]> points, double cell)
        {
            h = cell;
            pts = points.ToArray();
            var tmp = new Dictionary<long, List<int>>();
            for (int i = 0; i < pts.Length; i++)
            {
                long k = Key(pts[i]);
                if (!tmp.TryGetValue(k, out var l)) { l = new List<int>(); tmp[k] = l; }
                l.Add(i);
            }
            foreach (var kv in tmp) cells[kv.Key] = kv.Value.ToArray();
        }

        static long Pack(long x, long y, long z) => ((x + 100000) << 40) ^ ((y + 100000) << 20) ^ (z + 100000);
        long Key(double[] p) => Pack((long)Math.Floor(p[0] / h), (long)Math.Floor(p[1] / h), (long)Math.Floor(p[2] / h));

        /// <summary>ближайшая точка не дальше h; -1 - нет</summary>
        public int Nearest(double x, double y, double z, out double dist)
        {
            long cx = (long)Math.Floor(x / h), cy = (long)Math.Floor(y / h), cz = (long)Math.Floor(z / h);
            int best = -1; double bd = h * h;
            for (long a = -1; a <= 1; a++)
                for (long b = -1; b <= 1; b++)
                    for (long c = -1; c <= 1; c++)
                    {
                        if (!cells.TryGetValue(Pack(cx + a, cy + b, cz + c), out var l)) continue;
                        foreach (int i in l)
                        {
                            var p = pts[i];
                            double d = (p[0] - x) * (p[0] - x) + (p[1] - y) * (p[1] - y) + (p[2] - z) * (p[2] - z);
                            if (d < bd) { bd = d; best = i; }
                        }
                    }
            dist = Math.Sqrt(bd);
            return best;
        }

        public double[] this[int i] => pts[i];
    }

    /// <summary>
    /// Совмещение двух КТ одного пациента по костям (например, после операции - с КТ, на котором планировали цели).
    /// Перенос целей: в каждом позвонке своё жёсткое совмещение, потому что позвоночник между снимками изгибается.
    /// Порядок: грубый поиск сдвига по костной маске (4 мм, с учётом возможного разворота пациента на 180 град),
    /// ICP по кости всего участка, затем ICP по каждому позвонку отдельно.
    /// </summary>
    public class CtBoneRegistration
    {
        public class Group
        {
            public string name;
            public List<int> idx = new List<int>();
            public double[,] R; public double[] t;
            public double rms, inliers, ncc;
            public bool ok;
            public string note;
        }

        public CtVolumeHu src, dst;                // src - КТ с целями (до операции), dst - текущее КТ
        public List<double[]> entries_src = new List<double[]>(), tips_src = new List<double[]>();
        public List<string> names = new List<string>();
        public double[,] R_glob; public double[] t_glob;
        public double rms_glob;
        public List<Group> groups = new List<Group>();
        public Action<string> progress = s => Console.WriteLine(s);

        public short bone_lo = 250, bone_hi = 1800;   // кость без металла

        // ---------------- линейная алгебра 3x3 ----------------
        static double[,] Eye() { return new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } }; }
        static double[,] Mul(double[,] A, double[,] B)
        {
            var C = new double[3, 3];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) { double s = 0; for (int k = 0; k < 3; k++) s += A[i, k] * B[k, j]; C[i, j] = s; }
            return C;
        }
        static double[] Apply(double[,] R, double[] t, double[] p)
        {
            return new[] { R[0, 0] * p[0] + R[0, 1] * p[1] + R[0, 2] * p[2] + t[0],
                           R[1, 0] * p[0] + R[1, 1] * p[1] + R[1, 2] * p[2] + t[1],
                           R[2, 0] * p[0] + R[2, 1] * p[1] + R[2, 2] * p[2] + t[2] };
        }
        static double[,] Rot(int axis, double deg)
        {
            double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            var R = Eye();
            int i = (axis + 1) % 3, j = (axis + 2) % 3;
            R[i, i] = c; R[i, j] = -s; R[j, i] = s; R[j, j] = c;
            return R;
        }
        public static double AngleDeg(double[,] A, double[,] B)
        {
            double tr = 0;
            for (int i = 0; i < 3; i++) for (int k = 0; k < 3; k++) tr += A[k, i] * B[k, i];
            return Math.Acos(Math.Max(-1, Math.Min(1, (tr - 1) / 2))) * 180 / Math.PI;
        }

        /// <summary>жёсткое совмещение пар (метод Хорна, кватернион): B ~ R A + t</summary>
        static void Kabsch(List<double[]> A, List<double[]> B, out double[,] R, out double[] t)
        {
            int n = A.Count;
            var ca = new double[3]; var cb = new double[3];
            for (int i = 0; i < n; i++) for (int k = 0; k < 3; k++) { ca[k] += A[i][k] / n; cb[k] += B[i][k] / n; }
            double Sxx = 0, Sxy = 0, Sxz = 0, Syx = 0, Syy = 0, Syz = 0, Szx = 0, Szy = 0, Szz = 0;
            for (int i = 0; i < n; i++)
            {
                double ax = A[i][0] - ca[0], ay = A[i][1] - ca[1], az = A[i][2] - ca[2];
                double bx = B[i][0] - cb[0], by = B[i][1] - cb[1], bz = B[i][2] - cb[2];
                Sxx += ax * bx; Sxy += ax * by; Sxz += ax * bz; Syx += ay * bx; Syy += ay * by; Syz += ay * bz; Szx += az * bx; Szy += az * by; Szz += az * bz;
            }
            var N = new double[,] {
                { Sxx + Syy + Szz, Syz - Szy, Szx - Sxz, Sxy - Syx },
                { Syz - Szy, Sxx - Syy - Szz, Sxy + Syx, Szx + Sxz },
                { Szx - Sxz, Sxy + Syx, -Sxx + Syy - Szz, Syz + Szy },
                { Sxy - Syx, Szx + Sxz, Syz + Szy, -Sxx - Syy + Szz } };
            var q = MaxEigenvector4(N);
            double w = q[0], x = q[1], y = q[2], z = q[3];
            R = new double[,] {
                { w * w + x * x - y * y - z * z, 2 * (x * y - w * z), 2 * (x * z + w * y) },
                { 2 * (x * y + w * z), w * w - x * x + y * y - z * z, 2 * (y * z - w * x) },
                { 2 * (x * z - w * y), 2 * (y * z + w * x), w * w - x * x - y * y + z * z } };
            t = new double[3];
            for (int i = 0; i < 3; i++) t[i] = cb[i] - (R[i, 0] * ca[0] + R[i, 1] * ca[1] + R[i, 2] * ca[2]);
        }

        /// <summary>собственный вектор симметричной 4x4 с наибольшим собственным числом (метод Якоби)</summary>
        static double[] MaxEigenvector4(double[,] M)
        {
            var a = (double[,])M.Clone();
            var v = new double[4, 4];
            for (int i = 0; i < 4; i++) v[i, i] = 1;
            for (int sweep = 0; sweep < 60; sweep++)
            {
                double off = 0;
                for (int p = 0; p < 4; p++) for (int q = p + 1; q < 4; q++) off += a[p, q] * a[p, q];
                if (off < 1e-24) break;
                for (int p = 0; p < 4; p++)
                    for (int q = p + 1; q < 4; q++)
                    {
                        if (Math.Abs(a[p, q]) < 1e-30) continue;
                        double theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                        double tt = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                        if (theta == 0) tt = 1;
                        double cs = 1 / Math.Sqrt(tt * tt + 1), sn = tt * cs;
                        for (int k = 0; k < 4; k++)
                        {
                            double akp = a[k, p], akq = a[k, q];
                            a[k, p] = cs * akp - sn * akq; a[k, q] = sn * akp + cs * akq;
                        }
                        for (int k = 0; k < 4; k++)
                        {
                            double apk = a[p, k], aqk = a[q, k];
                            a[p, k] = cs * apk - sn * aqk; a[q, k] = sn * apk + cs * aqk;
                        }
                        for (int k = 0; k < 4; k++)
                        {
                            double vkp = v[k, p], vkq = v[k, q];
                            v[k, p] = cs * vkp - sn * vkq; v[k, q] = sn * vkp + cs * vkq;
                        }
                    }
            }
            int best = 0;
            for (int i = 1; i < 4; i++) if (a[i, i] > a[best, best]) best = i;
            var e = new[] { v[0, best], v[1, best], v[2, best], v[3, best] };
            double nrm = Math.Sqrt(e.Sum(x => x * x));
            for (int i = 0; i < 4; i++) e[i] /= nrm;
            return e;
        }

        /// <summary>ICP точка-точка с отбрасыванием худших пар; стадии - размер ячейки поиска (сначала крупно)</summary>
        static double Icp(List<double[]> srcPts, List<double[]> dstPts, ref double[,] R, ref double[] t, double trim, out double inl, double[] cells = null)
        {
            cells = cells ?? new[] { 8.0, 4.0, 2.0 };
            int[] iters = { 25, 25, 40 };
            double rms = double.MaxValue; inl = 0;
            for (int st = 0; st < cells.Length; st++)
            {
                var nn = new GridNN(dstPts, cells[st]);
                for (int it = 0; it < iters[Math.Min(st, iters.Length - 1)]; it++)
                {
                    var A = new List<double[]>(); var B = new List<double[]>(); var D = new List<double>();
                    var Rl = R; var tl = t;
                    var pairs = new (double[] a, double[] b, double d)[srcPts.Count];
                    Parallel.For(0, srcPts.Count, i =>
                    {
                        var q = Apply(Rl, tl, srcPts[i]);
                        int j = nn.Nearest(q[0], q[1], q[2], out double d);
                        if (j < 0) pairs[i] = (null, null, double.MaxValue);
                        else pairs[i] = (srcPts[i], nn[j], d);
                    });
                    var valid = pairs.Where(p => p.a != null).OrderBy(p => p.d).ToList();
                    inl = (double)valid.Count / Math.Max(1, srcPts.Count);
                    if (valid.Count < 30) return double.MaxValue;
                    int keep = Math.Max(30, (int)(valid.Count * trim));
                    double s2 = 0;
                    for (int i = 0; i < keep; i++) { A.Add(valid[i].a); B.Add(valid[i].b); s2 += valid[i].d * valid[i].d; }
                    double rms_new = Math.Sqrt(s2 / keep);
                    Kabsch(A, B, out double[,] R2, out double[] t2);
                    double change = Math.Abs(t2[0] - t[0]) + Math.Abs(t2[1] - t[1]) + Math.Abs(t2[2] - t[2]) + AngleDeg(R2, R);
                    R = R2; t = t2; rms = rms_new;
                    if (change < 1e-3) break;
                }
            }
            return rms;
        }

        /// <summary>
        /// уточнение по совпадению изображений (нормированная корреляция HU, окно -200..1500) внутри области позвонка:
        /// поиск по 6 параметрам (поворот вокруг центра области, сдвиг) с уменьшающимся шагом
        /// </summary>
        static double RefineNcc(List<double[]> pos, double[] a, HuBlock dstB, double[] center, ref double[,] R, ref double[] t)
        {
            int n = pos.Count;
            double ma = a.Average(), sa = Math.Sqrt(a.Sum(v => (v - ma) * (v - ma)));
            var R0 = R; var t0 = t;
            Func<double[], (double[,] R, double[] t)> T = x =>
            {
                var Rd = Mul(Mul(Rot(0, x[0]), Rot(1, x[1])), Rot(2, x[2]));
                var Rn = Mul(R0, Rd);
                var rc = Apply(Rd, new double[3], center);
                var d = new[] { center[0] - rc[0], center[1] - rc[1], center[2] - rc[2] };
                var td = Apply(R0, t0, d);
                return (Rn, new[] { td[0] + x[3], td[1] + x[4], td[2] + x[5] });
            };
            Func<double[], double> f = x =>
            {
                var tr = T(x);
                var b = new double[n];
                Parallel.For(0, n, i => { var q = Apply(tr.R, tr.t, pos[i]); b[i] = Math.Max(-200, Math.Min(1500, dstB.Sample(q))); });
                double mb = 0; for (int i = 0; i < n; i++) mb += b[i]; mb /= n;
                double sab = 0, sbb = 0;
                for (int i = 0; i < n; i++) { double db = b[i] - mb; sab += (a[i] - ma) * db; sbb += db * db; }
                return sbb < 1e-9 ? -1 : sab / (sa * Math.Sqrt(sbb));
            };
            var xb = new double[6];
            double fb = f(xb);
            foreach (double step in new[] { 2.0, 1.0, 0.5, 0.25, 0.12, 0.06 })
                for (int loop = 0; loop < 30; loop++)
                {
                    bool imp = false;
                    for (int k = 0; k < 6; k++)
                        foreach (double sg in new[] { 1.0, -1.0 })
                        {
                            var x = (double[])xb.Clone(); x[k] += sg * step;
                            double v = f(x);
                            if (v > fb + 1e-6) { fb = v; xb = x; imp = true; }
                        }
                    if (!imp) break;
                }
            var res = T(xb);
            R = res.R; t = res.t;
            return fb;
        }

        static List<double[]> Subsample(List<double[]> p, int maxN, int seed = 1)
        {
            if (p.Count <= maxN) return p;
            var rnd = new Random(seed);
            return p.OrderBy(x => rnd.Next()).Take(maxN).ToList();
        }

        static void BoxOf(IEnumerable<double[]> pts, double[] grow, out double[] mn, out double[] mx)
        {
            mn = new[] { double.MaxValue, double.MaxValue, double.MaxValue }; mx = new[] { double.MinValue, double.MinValue, double.MinValue };
            foreach (var p in pts) for (int a = 0; a < 3; a++) { mn[a] = Math.Min(mn[a], p[a]); mx[a] = Math.Max(mx[a], p[a]); }
            for (int a = 0; a < 3; a++) { mn[a] -= grow[a]; mx[a] += grow[a]; }
        }

        /// <summary>прямоугольник src (mn..mx), перенесённый в dst преобразованием (R, t), с запасом</summary>
        static void MapBox(double[] mn, double[] mx, double[,] R, double[] t, double grow, out double[] bmn, out double[] bmx)
        {
            var corners = new List<double[]>();
            for (int i = 0; i < 8; i++)
                corners.Add(Apply(R, t, new[] { (i & 1) == 0 ? mn[0] : mx[0], (i & 2) == 0 ? mn[1] : mx[1], (i & 4) == 0 ? mn[2] : mx[2] }));
            BoxOf(corners, new[] { grow, grow, grow }, out bmn, out bmx);
        }

        /// <summary>основной расчёт; groups - имена групп целей (позвонков): по префиксу имени до последнего «_»</summary>
        public void Run()
        {
            // ---------- 1. участок с целями в src ----------
            var all = entries_src.Concat(tips_src).ToList();
            BoxOf(all, new[] { 70.0, 70.0, 150.0 }, out double[] amn, out double[] amx);
            progress("КТ с целями (" + src.name + ", " + src.patient_position + "): чтение участка позвоночника...");
            var bsrc = src.ReadBlock(amn, amx, 1, progress);
            if (bsrc == null) throw new Exception("цели вне КТ " + src.name + " - это не то КТ, на котором их ставили?");

            // ---------- 2. грубый поиск: маска кости 4 мм ----------
            const double G = 4.0;
            var srcBone = bsrc.Points(amn, amx, bone_lo, bone_hi, 2);
            if (srcBone.Count < 500) throw new Exception("в КТ с целями мало кости рядом с целями");
            var srcCells = new HashSet<long>();
            var srcCoarse = new List<double[]>();
            foreach (var p in srcBone)
            {
                long k = ((long)Math.Floor(p[0] / G) + 5000) * 100000000L + ((long)Math.Floor(p[1] / G) + 5000) * 10000L + ((long)Math.Floor(p[2] / G) + 5000);
                if (srcCells.Add(k)) srcCoarse.Add(new[] { (Math.Floor(p[0] / G) + 0.5) * G, (Math.Floor(p[1] / G) + 0.5) * G, (Math.Floor(p[2] / G) + 0.5) * G });
            }
            var cs = new double[3];
            foreach (var p in srcCoarse) for (int a = 0; a < 3; a++) cs[a] += p[a] / srcCoarse.Count;
            var srcC = Subsample(srcCoarse.Select(p => new[] { p[0] - cs[0], p[1] - cs[1], p[2] - cs[2] }).ToList(), 1500, 2);

            progress("Текущее КТ (" + dst.name + ", " + dst.patient_position + "): маска кости всего объёма...");
            var dmn = new double[3]; var dmx = new double[3];
            dst.Bounds(dmn, dmx);
            int gx = (int)Math.Ceiling((dmx[0] - dmn[0]) / G) + 1, gy = (int)Math.Ceiling((dmx[1] - dmn[1]) / G) + 1, gz = (int)Math.Ceiling((dmx[2] - dmn[2]) / G) + 1;
            var occ = new byte[(long)gx * gy * gz];
            double zstep = Math.Abs(dst.zproj[dst.Count - 1] - dst.zproj[0]) / Math.Max(1, dst.Count - 1);
            int kstep = Math.Max(1, (int)Math.Round(2.0 / Math.Max(0.1, zstep)));
            int pstep = Math.Max(1, (int)Math.Round(2.0 / Math.Max(0.1, dst.ps_col)));
            var klist = new List<int>();
            for (int k = 0; k < dst.Count; k += kstep) klist.Add(k);
            int doneK = 0;
            Parallel.For(0, klist.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, ii =>
            {
                int k = klist[ii];
                var s = dst.ReadSlice(k);
                var P = new double[3];
                for (int y = 0; y < dst.rows; y += pstep)
                    for (int x = 0; x < dst.cols; x += pstep)
                    {
                        short v = s[y * dst.cols + x];
                        if (v < bone_lo || v >= bone_hi) continue;
                        dst.PixToLps(x, y, k, P);
                        int ix = (int)((P[0] - dmn[0]) / G), iy = (int)((P[1] - dmn[1]) / G), iz = (int)((P[2] - dmn[2]) / G);
                        if (ix < 0 || iy < 0 || iz < 0 || ix >= gx || iy >= gy || iz >= gz) continue;
                        occ[((long)iz * gy + iy) * gx + ix] = 1;
                    }
                int d = System.Threading.Interlocked.Increment(ref doneK);
                if (d % 200 == 0) progress(dst.name + ": маска кости " + d + " из " + klist.Count + " срезов");
            });
            // размытие: число занятых соседей 3x3x3 - чтобы мелкое несовпадение формы не обнуляло совпадение
            var blur = new byte[occ.Length];
            Parallel.For(1, gz - 1, iz =>
            {
                for (int iy = 1; iy < gy - 1; iy++)
                    for (int ix = 1; ix < gx - 1; ix++)
                    {
                        int s = 0;
                        for (int a = -1; a <= 1; a++) for (int b = -1; b <= 1; b++) for (int c = -1; c <= 1; c++)
                                    s += occ[((long)(iz + a) * gy + iy + b) * gx + ix + c];
                        blur[((long)iz * gy + iy) * gx + ix] = (byte)(occ[((long)iz * gy + iy) * gx + ix] * 27 + s);
                    }
            });

            // варианты разворота: пациент на снимках может лежать иначе, или положение (HFS/HFP) записано неверно
            var flips = new List<double[,]> { Eye(), new double[,] { { -1, 0, 0 }, { 0, -1, 0 }, { 0, 0, 1 } },
                                              new double[,] { { -1, 0, 0 }, { 0, 1, 0 }, { 0, 0, -1 } }, new double[,] { { 1, 0, 0 }, { 0, -1, 0 }, { 0, 0, -1 } } };
            double bestScore = -1; double[,] bestR = null; double[] bestT = null;
            foreach (var F in flips)
            {
                var q = srcC.Select(p => Apply(F, new double[3], p)).ToArray();
                double[] qmn = { q.Min(p => p[0]), q.Min(p => p[1]), q.Min(p => p[2]) };
                double[] qmx = { q.Max(p => p[0]), q.Max(p => p[1]), q.Max(p => p[2]) };
                // центр участка пробегает весь объём текущего КТ с шагом 2 ячейки, затем уточнение
                int cx0 = (int)Math.Ceiling(-qmn[0] / G), cx1 = gx - 1 - (int)Math.Ceiling(qmx[0] / G);
                int cy0 = (int)Math.Ceiling(-qmn[1] / G), cy1 = gy - 1 - (int)Math.Ceiling(qmx[1] / G);
                int cz0 = (int)Math.Ceiling(-qmn[2] / G), cz1 = gz - 1 - (int)Math.Ceiling(qmx[2] / G);
                if (cx1 < cx0 || cy1 < cy0 || cz1 < cz0) continue;
                var qi = q.Select(p => new[] { (int)Math.Round(p[0] / G), (int)Math.Round(p[1] / G), (int)Math.Round(p[2] / G) }).ToArray();
                Func<int, int, int, double> score = (cx, cy, cz) =>
                {
                    double s = 0;
                    foreach (var p in qi)
                    {
                        int x = cx + p[0], y = cy + p[1], z = cz + p[2];
                        if (x < 0 || y < 0 || z < 0 || x >= gx || y >= gy || z >= gz) continue;
                        s += blur[((long)z * gy + y) * gx + x];
                    }
                    return s;
                };
                double fb = -1; int bx = 0, by = 0, bz = 0;
                object lk = new object();
                Parallel.For(0, (cz1 - cz0) / 2 + 1, zi =>
                {
                    int cz = cz0 + zi * 2;
                    double lb = -1; int lx = 0, ly = 0;
                    for (int cy = cy0; cy <= cy1; cy += 2)
                        for (int cx = cx0; cx <= cx1; cx += 2)
                        {
                            double s = score(cx, cy, cz);
                            if (s > lb) { lb = s; lx = cx; ly = cy; }
                        }
                    lock (lk) if (lb > fb) { fb = lb; bx = lx; by = ly; bz = cz; }
                });
                for (int dz = -2; dz <= 2; dz++) for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                        {
                            double s = score(bx + dx, by + dy, bz + dz);
                            if (s > fb) { fb = s; bx += dx; by += dy; bz += dz; }
                        }
                double norm = fb / (54.0 * qi.Length);
                progress("грубый поиск, разворот " + (flips.IndexOf(F)) + ": совпадение " + Math.Round(norm * 100) + "%");
                if (norm > bestScore)
                {
                    bestScore = norm; bestR = F;
                    var cdst = new[] { dmn[0] + bx * G, dmn[1] + by * G, dmn[2] + bz * G };
                    var fc = Apply(F, new double[3], cs);
                    bestT = new[] { cdst[0] - fc[0], cdst[1] - fc[1], cdst[2] - fc[2] };
                }
            }
            if (bestR == null) throw new Exception("грубое совмещение не найдено");
            occ = null; blur = null;

            // ---------- 3. ICP по всему участку ----------
            MapBox(amn, amx, bestR, bestT, 40, out double[] bmn, out double[] bmx);
            progress("Текущее КТ: чтение участка позвоночника...");
            var bdst = dst.ReadBlock(bmn, bmx, 1, progress);
            if (bdst == null) throw new Exception("участок с целями вне текущего КТ");
            var dstBone = bdst.Points(bmn, bmx, bone_lo, bone_hi, 2);
            var srcG = Subsample(srcBone, 8000, 3);
            double best_rms = double.MaxValue; double[,] Rg = null; double[] tg = null;
            var starts = new List<double[,]> { Eye() };
            foreach (int ax in new[] { 0, 1, 2 }) foreach (double d in new[] { -12.0, 12.0 }) starts.Add(Rot(ax, d));
            foreach (var S in starts)
            {
                // малый поворот вокруг центра участка
                var R0 = Mul(bestR, S);
                var c1 = Apply(bestR, bestT, cs); var c0 = Apply(R0, new double[3], cs);
                var t0 = new[] { c1[0] - c0[0], c1[1] - c0[1], c1[2] - c0[2] };
                double rms = Icp(srcG, dstBone, ref R0, ref t0, 0.8, out double inl);
                if (rms < best_rms) { best_rms = rms; Rg = R0; tg = t0; }
            }
            R_glob = Rg; t_glob = tg; rms_glob = best_rms;
            progress("совмещение участка: СКО " + Math.Round(best_rms, 2) + " мм");

            // ---------- 4. по позвонкам ----------
            var gnames = names.Select(nm => { int k = nm.LastIndexOf('_'); return k > 0 ? nm.Substring(0, k) : nm; }).ToList();
            foreach (var gname in gnames.Distinct())
            {
                var g = new Group { name = gname };
                for (int i = 0; i < names.Count; i++) if (gnames[i] == gname) g.idx.Add(i);
                var gp = g.idx.SelectMany(i => new[] { entries_src[i], tips_src[i] }).ToList();
                BoxOf(gp, new[] { 14.0, 14.0, 10.0 }, out double[] gmn, out double[] gmx);
                var A = bsrc.Points(gmn, gmx, bone_lo, bone_hi, 1);
                MapBox(gmn, gmx, R_glob, t_glob, 20, out double[] hmn, out double[] hmx);
                var B = bdst.Points(hmn, hmx, bone_lo, bone_hi, 1);
                if (A.Count < 300 || B.Count < 300) { g.R = R_glob; g.t = t_glob; g.ok = false; g.note = "мало кости - перенос по всему участку"; groups.Add(g); continue; }
                var As = Subsample(A, 6000, 4);
                // воксели позвонка для уточнения по изображению
                var vpos = new List<double[]>(); var vval = new List<double>();
                bsrc.Voxels(gmn, gmx, vpos, vval);
                var rnd = new Random(5);
                var sel = Enumerable.Range(0, vpos.Count).OrderBy(x => rnd.Next()).Take(20000).ToArray();
                var spos = sel.Select(i => vpos[i]).ToList();
                var sval = sel.Select(i => Math.Max(-200, Math.Min(1500, vval[i]))).ToArray();
                var gc = new double[3];
                foreach (var p in gp) for (int a = 0; a < 3; a++) gc[a] += p[a] / gp.Count;
                double brms = double.MaxValue, binl = 0, bncc = -2; double[,] bR = null; double[] bt = null;
                // несколько стартов вдоль оси позвоночника - чтобы не совместиться с соседним позвонком
                var axis = new[] { R_glob[0, 2], R_glob[1, 2], R_glob[2, 2] };
                foreach (double dz in new[] { 0.0, -4, 4, -8, 8 })
                {
                    var R0 = R_glob; var t0 = new[] { t_glob[0] + axis[0] * dz, t_glob[1] + axis[1] * dz, t_glob[2] + axis[2] * dz };
                    double rms = Icp(As, B, ref R0, ref t0, 0.8, out double inl, new[] { 4.0, 2.0, 1.5 });
                    if (rms > 3) continue;
                    // ICP по порогу кости может съехать вдоль позвоночника; окончательно - по совпадению изображений
                    double ncc = RefineNcc(spos, sval, bdst, gc, ref R0, ref t0);
                    if (ncc > bncc) { bncc = ncc; brms = rms; binl = inl; bR = R0; bt = t0; }
                }
                if (bR == null) { g.R = R_glob; g.t = t_glob; g.ok = false; g.note = "позвонок не совместился - перенос по всему участку"; groups.Add(g); progress(gname + ": " + g.note); continue; }
                g.rms = brms; g.inliers = binl; g.ncc = bncc;
                g.ok = bncc > 0.7 && AngleDeg(bR, R_glob) < 25;
                if (g.ok) { g.R = bR; g.t = bt; }
                else { g.R = R_glob; g.t = t_glob; g.note = "совмещение позвонка ненадёжно - перенос по всему участку"; }
                groups.Add(g);
                progress(gname + ": совпадение изображений " + Math.Round(bncc, 3) + " (ICP: СКО " + Math.Round(brms, 2) + " мм)" + (g.ok ? "" : " - " + g.note));
            }
        }

        public double[] Map(int i, double[] p)
        {
            foreach (var g in groups) if (g.idx.Contains(i)) return Apply(g.R, g.t, p);
            return Apply(R_glob, t_glob, p);
        }

        public string Report()
        {
            var s = new System.Text.StringBuilder();
            s.AppendLine("Совмещение «" + src.name + "» (" + src.patient_position + ") -> «" + dst.name + "» (" + dst.patient_position + ")");
            s.AppendLine("по всему участку: СКО " + Math.Round(rms_glob, 2) + " мм");
            foreach (var g in groups)
                s.AppendLine(g.name + ": совпадение " + Math.Round(g.ncc, 3) + " (1 - идеально), отличие поворота от участка " + Math.Round(AngleDeg(g.R, R_glob), 1) + " град" + (g.ok ? "" : " (" + g.note + ")"));
            if (src.patient_position != dst.patient_position && src.patient_position != "" && dst.patient_position != "")
                s.AppendLine("Положение пациента в DICOM разное (" + src.patient_position + " / " + dst.patient_position + "): если пациент лежал одинаково, в одном из КТ оно записано неверно - для совмещения это учтено.");
            return s.ToString();
        }
    }
}

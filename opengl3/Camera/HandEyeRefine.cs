using Emgu.CV;
using System;
using System.Collections.Generic;

namespace opengl3
{
    /// <summary>
    /// Совместное уточнение hand-eye для навигации: база робота в системе камер (base_in_world)
    /// и маркер на фланце (marker_in_flange) по всем позам сразу.
    ///
    /// Модель позы маркера: marker_in_world_i = base_in_world * flange_in_base_i * marker_in_flange.
    /// Минимизируется расхождение предсказанной и измеренной позы маркера (положение в мм и ориентация
    /// с весом RotWeightMmPerRad), методом Левенберга-Марквардта. Позы с большой ошибкой получают меньший вес
    /// (функция Хьюбера), поэтому отдельные плохие позы не тянут решение.
    /// Начальное приближение - результат CalibrateHandEye (Park) и база по "центральной" позе.
    /// </summary>
    public static class HandEyeRefine
    {
        /// <summary>вес ориентации: сколько мм ошибки положения эквивалентно 1 рад ошибки ориентации маркера</summary>
        public static double RotWeightMmPerRad = 100;
        /// <summary>считать ли точность "исключи одну позу и предскажи её" (честная оценка на новых позах)</summary>
        public static bool ComputeLeaveOneOut = true;

        public class Result
        {
            public Matrix<double> base_in_world;
            public Matrix<double> marker_in_flange;
            public Matrix<double> flange_in_marker;
            public double[] pos_err_mm;     // ошибка положения маркера по позам
            public double[] rot_err_deg;    // ошибка ориентации маркера по позам
            public double[] weights;        // итоговые веса поз (1 - полный, меньше - поза подозрительная)
            public double[] loo_pos_err_mm; // ошибка позы, исключённой из расчёта (null если не считалась)
        }

        /// <param name="Ms_marker_in_world">маркер в системе камер по позам (мм)</param>
        /// <param name="Ms_flange_in_base">фланец в системе робота по позам (прямая кинематика, мм)</param>
        /// <param name="flange_in_marker_init">начальное приближение (результат CalibrateHandEye)</param>
        public static Result Refine(Matrix<double>[] Ms_marker_in_world, Matrix<double>[] Ms_flange_in_base, Matrix<double> flange_in_marker_init)
        {
            int n = Ms_marker_in_world.Length;
            if (n < 3 || Ms_flange_in_base.Length != n) return null;

            var M = new double[n][,];
            var F = new double[n][,];
            for (int i = 0; i < n; i++)
            {
                M[i] = ToArr(Ms_marker_in_world[i]);
                F[i] = ToArr(Ms_flange_in_base[i]);
            }
            var Xr = ToArr(flange_in_marker_init);
            var Xm0 = InvRigid(Xr);

            // начальная база: по каждой позе base_i = marker_i * flange_in_marker * base_in_flange_i,
            // берётся поза, у которой база ближе всего к остальным (медоид)
            var Bi = new double[n][,];
            for (int i = 0; i < n; i++) Bi[i] = Mul(Mul(M[i], Xr), InvRigid(F[i]));
            int med = 0;
            double best = double.MaxValue;
            for (int i = 0; i < n; i++)
            {
                double s = 0;
                for (int j = 0; j < n; j++) s += Dist(Bi[i], Bi[j]);
                if (s < best) { best = s; med = i; }
            }
            var B0 = Bi[med];

            var all = new List<int>();
            for (int i = 0; i < n; i++) all.Add(i);

            double[,] B, Xm;
            double[] w;
            Solve(M, F, B0, Xm0, all, out B, out Xm, out w);

            var res = new Result
            {
                base_in_world = ToMatrix(B),
                marker_in_flange = ToMatrix(Xm),
                flange_in_marker = ToMatrix(InvRigid(Xm)),
                pos_err_mm = new double[n],
                rot_err_deg = new double[n],
                weights = w
            };
            for (int i = 0; i < n; i++)
            {
                double pe, ae;
                PoseError(M[i], F[i], B, Xm, out pe, out ae);
                res.pos_err_mm[i] = pe;
                res.rot_err_deg[i] = ae;
            }

            if (ComputeLeaveOneOut && n >= 4)
            {
                res.loo_pos_err_mm = new double[n];
                for (int o = 0; o < n; o++)
                {
                    var tr = new List<int>(all);
                    tr.Remove(o);
                    double[,] B2, X2;
                    double[] w2;
                    Solve(M, F, B0, Xm0, tr, out B2, out X2, out w2);
                    double pe, ae;
                    PoseError(M[o], F[o], B2, X2, out pe, out ae);
                    res.loo_pos_err_mm[o] = pe;
                }
            }
            Print(res, M, F, B0, Xm0);
            return res;
        }

        static void Print(Result r, double[][,] M, double[][,] F, double[,] B0, double[,] Xm0)
        {
            int n = r.pos_err_mm.Length;
            double s0 = 0, s1 = 0, sa = 0, mx = 0;
            for (int i = 0; i < n; i++)
            {
                double pe, ae;
                PoseError(M[i], F[i], B0, Xm0, out pe, out ae);
                s0 += pe * pe;
                s1 += r.pos_err_mm[i] * r.pos_err_mm[i];
                sa += r.rot_err_deg[i] * r.rot_err_deg[i];
                mx = Math.Max(mx, r.pos_err_mm[i]);
            }
            Console.WriteLine("\nhandeye refine: поз " + n);
            Console.WriteLine("  до уточнения (Park): ошибка положения маркера rms " + Math.Round(Math.Sqrt(s0 / n), 3) + " мм");
            Console.WriteLine("  после: rms " + Math.Round(Math.Sqrt(s1 / n), 3) + " мм, макс " + Math.Round(mx, 3)
                + " мм; ориентация rms " + Math.Round(Math.Sqrt(sa / n), 3) + " град");
            Console.WriteLine("  поза | ошибка, мм | ориентация, град | вес" + (r.loo_pos_err_mm != null ? " | без этой позы, мм" : ""));
            for (int i = 0; i < n; i++)
            {
                Console.WriteLine("  " + i + " | " + Math.Round(r.pos_err_mm[i], 3) + " | " + Math.Round(r.rot_err_deg[i], 3)
                    + " | " + Math.Round(r.weights[i], 2) + (r.loo_pos_err_mm != null ? " | " + Math.Round(r.loo_pos_err_mm[i], 3) : ""));
            }
            if (r.loo_pos_err_mm != null)
            {
                var l = (double[])r.loo_pos_err_mm.Clone();
                Array.Sort(l);
                double sl = 0;
                foreach (var x in l) sl += x * x;
                Console.WriteLine("  без каждой позы по очереди (точность на новых позах): медиана " + Math.Round(l[n / 2], 3)
                    + " мм, rms " + Math.Round(Math.Sqrt(sl / n), 3) + " мм, макс " + Math.Round(l[n - 1], 3) + " мм");
            }
            Console.WriteLine("base_in_world: " + new RobotFrame(r.base_in_world).ToString());
            Console.WriteLine("flange_in_marker: " + new RobotFrame(r.flange_in_marker).ToString());
        }

        /// <summary>ошибка положения (мм) и ориентации (град) предсказанной позы маркера</summary>
        static void PoseError(double[,] M, double[,] F, double[,] B, double[,] Xm, out double pos_mm, out double rot_deg)
        {
            var P = Mul(Mul(B, F), Xm);
            pos_mm = Dist(P, M);
            rot_deg = Norm3(LogR(RelRot(M, P))) * 180 / Math.PI;
        }

        // ---------- оптимизация ----------
        static void Solve(double[][,] M, double[][,] F, double[,] B0, double[,] Xm0, List<int> idx,
            out double[,] B, out double[,] Xm, out double[] w)
        {
            int n = M.Length;
            B = (double[,])B0.Clone();
            Xm = (double[,])Xm0.Clone();
            w = new double[n];
            for (int i = 0; i < n; i++) w[i] = 1;

            for (int irls = 0; irls < 6; irls++)
            {
                Lm(M, F, ref B, ref Xm, idx, w);

                // веса Хьюбера по суммарной ошибке позы
                var norms = new double[n];
                var used = new List<double>();
                for (int i = 0; i < n; i++)
                {
                    var r = PoseResidual(M[i], F[i], B, Xm);
                    double s = 0;
                    foreach (var x in r) s += x * x;
                    norms[i] = Math.Sqrt(s);
                    if (idx.Contains(i)) used.Add(norms[i]);
                }
                used.Sort();
                double k = Math.Max(1.5 * used[used.Count / 2], 0.5);
                for (int i = 0; i < n; i++) w[i] = norms[i] <= k ? 1.0 : k / norms[i];
            }
        }

        static void Lm(double[][,] M, double[][,] F, ref double[,] B, ref double[,] Xm, List<int> idx, double[] w)
        {
            const int P = 12;
            double lambda = 1e-3;
            var Bc = B;
            var Xc = Xm;
            Func<double[], double[]> resid = dp =>
            {
                var Bb = Mul(Bc, Exp6(dp, 0));
                var Xx = Mul(Xc, Exp6(dp, 6));
                var r = new double[idx.Count * 6];
                for (int t = 0; t < idx.Count; t++)
                {
                    int i = idx[t];
                    var ri = PoseResidual(M[i], F[i], Bb, Xx);
                    double sw = Math.Sqrt(w[i]);
                    for (int j = 0; j < 6; j++) r[t * 6 + j] = sw * ri[j];
                }
                return r;
            };

            for (int it = 0; it < 60; it++)
            {
                var zero = new double[P];
                var r0 = resid(zero);
                double c0 = Dot(r0, r0);
                int m = r0.Length;
                var J = new double[m, P];
                const double eps = 1e-6;
                for (int j = 0; j < P; j++)
                {
                    var dp = new double[P];
                    dp[j] = eps;
                    var r1 = resid(dp);
                    for (int i = 0; i < m; i++) J[i, j] = (r1[i] - r0[i]) / eps;
                }
                var A = new double[P, P];
                var g = new double[P];
                for (int a = 0; a < P; a++)
                {
                    for (int b = 0; b < P; b++)
                    {
                        double s = 0;
                        for (int i = 0; i < m; i++) s += J[i, a] * J[i, b];
                        A[a, b] = s;
                    }
                    double sg = 0;
                    for (int i = 0; i < m; i++) sg += J[i, a] * r0[i];
                    g[a] = -sg;
                }

                bool accepted = false;
                double[] step = null;
                for (int tries = 0; tries < 12; tries++)
                {
                    var Al = (double[,])A.Clone();
                    for (int a = 0; a < P; a++) Al[a, a] += lambda * A[a, a] + 1e-12;
                    step = SolveLinear(Al, g);
                    if (step == null) { lambda *= 10; continue; }
                    var rn = resid(step);
                    if (Dot(rn, rn) < c0)
                    {
                        Bc = Mul(Bc, Exp6(step, 0));
                        Xc = Mul(Xc, Exp6(step, 6));
                        lambda = Math.Max(lambda / 3, 1e-12);
                        accepted = true;
                        break;
                    }
                    lambda *= 5;
                }
                if (!accepted || step == null || Math.Sqrt(Dot(step, step)) < 1e-10) break;
            }
            B = Bc;
            Xm = Xc;
        }

        /// <summary>невязка позы маркера: положение (мм) и ориентация (рад * RotWeightMmPerRad)</summary>
        static double[] PoseResidual(double[,] M, double[,] F, double[,] B, double[,] Xm)
        {
            var P = Mul(Mul(B, F), Xm);
            var rv = LogR(RelRot(M, P));
            double k = RotWeightMmPerRad;
            return new[] { P[0, 3] - M[0, 3], P[1, 3] - M[1, 3], P[2, 3] - M[2, 3], rv[0] * k, rv[1] * k, rv[2] * k };
        }

        // ---------- линейная алгебра (матрицы 4x4 как double[4,4]) ----------
        static double[,] ToArr(Matrix<double> m)
        {
            var a = new double[4, 4];
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) a[i, j] = m[i, j];
            return a;
        }

        static Matrix<double> ToMatrix(double[,] a)
        {
            var m = new Matrix<double>(4, 4);
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) m[i, j] = a[i, j];
            return m;
        }

        static double[,] Mul(double[,] a, double[,] b)
        {
            var r = new double[4, 4];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                    r[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j] + a[i, 3] * b[3, j];
            return r;
        }

        static double[,] InvRigid(double[,] a)
        {
            var r = new double[4, 4];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) r[i, j] = a[j, i];
            for (int i = 0; i < 3; i++) r[i, 3] = -(r[i, 0] * a[0, 3] + r[i, 1] * a[1, 3] + r[i, 2] * a[2, 3]);
            r[3, 3] = 1;
            return r;
        }

        static double Dist(double[,] a, double[,] b)
        {
            double dx = a[0, 3] - b[0, 3], dy = a[1, 3] - b[1, 3], dz = a[2, 3] - b[2, 3];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>поворот R_a^T * R_b (3x3)</summary>
        static double[,] RelRot(double[,] a, double[,] b)
        {
            var r = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    r[i, j] = a[0, i] * b[0, j] + a[1, i] * b[1, j] + a[2, i] * b[2, j];
            return r;
        }

        static double Norm3(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

        static double Dot(double[] a, double[] b)
        {
            double s = 0;
            for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
            return s;
        }

        /// <summary>вектор поворота (ось * угол) матрицы поворота 3x3</summary>
        static double[] LogR(double[,] m)
        {
            double c = (m[0, 0] + m[1, 1] + m[2, 2] - 1) / 2;
            c = Math.Min(1, Math.Max(-1, c));
            double a = Math.Acos(c);
            if (a < 1e-12)
                return new[] { (m[2, 1] - m[1, 2]) / 2, (m[0, 2] - m[2, 0]) / 2, (m[1, 0] - m[0, 1]) / 2 };
            if (a > Math.PI - 1e-6)
            {
                var ax = new double[3];
                for (int i = 0; i < 3; i++) ax[i] = Math.Sqrt(Math.Max((m[i, i] + 1) / 2, 0));
                int k = 0;
                if (ax[1] > ax[k]) k = 1;
                if (ax[2] > ax[k]) k = 2;
                var v = new double[3];
                for (int j = 0; j < 3; j++) v[j] = j == k ? ax[k] : (m[k, j] + m[j, k]) / (4 * ax[k]);
                double nv = Norm3(v);
                return new[] { v[0] / nv * a, v[1] / nv * a, v[2] / nv * a };
            }
            double s = 2 * Math.Sin(a);
            return new[] { (m[2, 1] - m[1, 2]) / s * a, (m[0, 2] - m[2, 0]) / s * a, (m[1, 0] - m[0, 1]) / s * a };
        }

        /// <summary>малое преобразование: p[off..off+2] - сдвиг (мм), p[off+3..off+5] - вектор поворота (рад)</summary>
        static double[,] Exp6(double[] p, int off)
        {
            var r = new double[4, 4];
            double wx = p[off + 3], wy = p[off + 4], wz = p[off + 5];
            double a = Math.Sqrt(wx * wx + wy * wy + wz * wz);
            if (a < 1e-15)
            {
                r[0, 0] = r[1, 1] = r[2, 2] = 1;
            }
            else
            {
                double kx = wx / a, ky = wy / a, kz = wz / a;
                double s = Math.Sin(a), c = Math.Cos(a), t = 1 - c;
                r[0, 0] = c + kx * kx * t; r[0, 1] = kx * ky * t - kz * s; r[0, 2] = kx * kz * t + ky * s;
                r[1, 0] = ky * kx * t + kz * s; r[1, 1] = c + ky * ky * t; r[1, 2] = ky * kz * t - kx * s;
                r[2, 0] = kz * kx * t - ky * s; r[2, 1] = kz * ky * t + kx * s; r[2, 2] = c + kz * kz * t;
            }
            r[0, 3] = p[off];
            r[1, 3] = p[off + 1];
            r[2, 3] = p[off + 2];
            r[3, 3] = 1;
            return r;
        }

        /// <summary>A*x = b методом Гаусса с выбором главного элемента; null если система вырождена</summary>
        static double[] SolveLinear(double[,] A, double[] b)
        {
            int n = b.Length;
            A = (double[,])A.Clone();
            b = (double[])b.Clone();
            for (int c = 0; c < n; c++)
            {
                int p = c;
                for (int r = c + 1; r < n; r++) if (Math.Abs(A[r, c]) > Math.Abs(A[p, c])) p = r;
                if (Math.Abs(A[p, c]) < 1e-18) return null;
                if (p != c)
                {
                    for (int k = 0; k < n; k++) { var t = A[p, k]; A[p, k] = A[c, k]; A[c, k] = t; }
                    var tb = b[p]; b[p] = b[c]; b[c] = tb;
                }
                for (int r = c + 1; r < n; r++)
                {
                    double f = A[r, c] / A[c, c];
                    if (f == 0) continue;
                    for (int k = c; k < n; k++) A[r, k] -= f * A[c, k];
                    b[r] -= f * b[c];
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
    }
}

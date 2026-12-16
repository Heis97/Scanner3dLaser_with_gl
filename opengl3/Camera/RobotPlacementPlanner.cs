using Emgu.CV;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace opengl3
{
    /// <summary>
    /// Исходные данные оценки расстановки робота. Все матрицы 4x4, мм.
    /// Система мира - система камер навигации (как M_base_in_world и matrix_model_to_camera1).
    /// </summary>
    public class PlacementInput
    {
        public List<string> target_names = new List<string>();
        /// <summary>цели в системе модели (NavigTarget.M_self): начало - вход, ось Z - вглубь</summary>
        public List<Matrix<double>> targets_in_model = new List<Matrix<double>>();
        /// <summary>модель в системе камер</summary>
        public Matrix<double> M_model_in_world;
        /// <summary>текущая база робота в системе камер; кандидаты - её сдвиги в плоскости XY базы</summary>
        public Matrix<double> M_base_in_world;
        /// <summary>кончик инструмента во фланце (ось Z инструмента - ось сверления)</summary>
        public Matrix<double> M_tool_in_flange;
        /// <summary>маркер модели в системе модели и его сферы в системе маркера</summary>
        public Matrix<double> M_model_marker_in_model;
        public Point3d_GL[] model_marker_pts;
        /// <summary>маркер на фланце в системе фланца и его сферы в системе маркера</summary>
        public Matrix<double> M_robot_marker_in_flange;
        public Point3d_GL[] robot_marker_pts;
        /// <summary>центры камер в системе мира</summary>
        public Point3d_GL[] cameras = new[] { new Point3d_GL(0, 0, 0) };
        /// <summary>наибольший угол между осью Z маркера и направлением на камеру, град</summary>
        public double max_view_angle_deg = 70;
        /// <summary>какой стороной маркер смотрит на камеры: +1 - стороной +Z, -1 - стороной -Z, 0 - любой</summary>
        public int model_marker_side = 0, robot_marker_side = 0;
        /// <summary>
        /// инструмент - прямоугольный блок: центр и размеры в системе кончика инструмента (оси блока = оси инструмента,
        /// Z - ось сверления к кончику, поэтому центр корпуса обычно с отрицательным Z; свободная часть сверла в блок не входит)
        /// </summary>
        public Point3d_GL box_center_in_tool = new Point3d_GL(0, 0, -80);
        public Point3d_GL box_size = new Point3d_GL(80, 80, 120);
        /// <summary>звенья робота - капсулы между осями суставов, радиус</summary>
        public double link_radius = 60;
        /// <summary>радиус сферы маркера</summary>
        public double sphere_radius = 8;
        /// <summary>запас до маркера и до тела, мм</summary>
        public double margin = 15;
        /// <summary>участок луча у самой сферы, который не проверяется на перекрытие (крепление маркера), мм</summary>
        public double ray_skip_mm = 40;
        /// <summary>точка подхода и глубина на оси цели, как во вкладке исполнения</summary>
        public double safe_mm = 150, depth_mm = 0;
        /// <summary>допустимые конфигурации робота (turn); при подключённом роботе - только текущая</summary>
        public int[] turns = { 0, 1, 2, 3, 4, 5, 6, 7 };
        /// <summary>текущие углы робота, град (для выбора решения обратной кинематики); может быть null</summary>
        public double[] q_ref_deg;
        public double theta_step_deg = 30;
        /// <summary>наибольший поворот сустава между соседними проверяемыми позами на оси, град</summary>
        public double max_joint_step_deg = 40;
        /// <summary>точка модели внутри тела/стола по КТ; null - тело не проверяется</summary>
        public Func<Point3d_GL, bool> body_at_model;
        /// <summary>границы объёма КТ в системе модели (для лучей через тело)</summary>
        public Point3d_GL body_min, body_max;
        /// <summary>сетка сдвигов базы в её плоскости XY (и по Z), мм</summary>
        public double range_x = 400, range_y = 400, range_z = 0, step = 100, step_z = 100;
    }

    public class PlacementTargetResult
    {
        public string name;
        public bool ok;
        public string reason;
        public double theta_deg;
        public int turn = -1;
        public double[] q_approach_rad, q_target_rad;
        /// <summary>цель не прошла: поза робота, на которой проверка дошла дальше всего (для показа призраком)</summary>
        public double[] q_fail_rad;
        /// <summary>точка касания тела/стола в системе модели (КТ), мм; null - причина не в теле</summary>
        public double[] hit_model;
        /// <summary>наименьший зазор луча от камеры до сфер маркеров до звеньев робота, мм</summary>
        public double clearance_mm = double.NaN;
    }

    public class PlacementResult
    {
        /// <summary>сдвиг базы в её собственной системе, мм</summary>
        public double dx, dy, dz;
        public Matrix<double> M_base_in_world;
        public List<PlacementTargetResult> targets = new List<PlacementTargetResult>();
        public int n_ok;
        public double min_clearance = double.NaN;
        public string error;

        public string Summary()
        {
            if (error != null) return error;
            var s = "сдвиг базы (в системе базы) X " + Math.Round(dx) + ", Y " + Math.Round(dy) + (dz != 0 ? ", Z " + Math.Round(dz) : "") + " мм: " +
                n_ok + " из " + targets.Count + " целей" + (double.IsNaN(min_clearance) ? "" : ", наименьший зазор лучей " + Math.Round(min_clearance) + " мм");
            return s;
        }

        public string Details()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(Summary());
            foreach (var t in targets)
            {
                if (t.ok) sb.AppendLine("  " + t.name + ": ок, поворот " + Math.Round(t.theta_deg) + " град, конф. " + t.turn +
                    (double.IsNaN(t.clearance_mm) ? "" : ", зазор " + Math.Round(t.clearance_mm) + " мм"));
                else sb.AppendLine("  " + t.name + ": НЕТ - " + t.reason);
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Оценка расстановки робота: для каждой цели перебирается поворот инструмента вокруг оси цели и конфигурация,
    /// проверяются позы на оси (подход, середина, цель):
    ///   1) обратная кинематика без скачков суставов;
    ///   2) звенья (капсулы) и инструмент (блок) не задевают сферы маркера модели;
    ///   3) звенья и инструмент не входят в тело и стол по КТ;
    ///   4) маркер модели виден всеми камерами: смотрит на них не круче max_view_angle_deg, лучи не перекрыты
    ///      звеньями, инструментом и телом;
    ///   5) то же для маркера на фланце.
    /// Поиск расстановки - перебор сдвигов базы по сетке в её плоскости XY (поворот базы вокруг Z не перебирается:
    /// его повторяет первый сустав).
    /// </summary>
    public static class RobotPlacementPlanner
    {
        // ---------- малая линейная алгебра: матрицы 4x4 построчно в double[16], точки double[3] ----------
        static double[] M16(Matrix<double> m)
        {
            var r = new double[16];
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) r[i * 4 + j] = m[i, j];
            return r;
        }
        static double[] Mul(double[] a, double[] b)
        {
            var r = new double[16];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                {
                    double s = 0;
                    for (int k = 0; k < 4; k++) s += a[i * 4 + k] * b[k * 4 + j];
                    r[i * 4 + j] = s;
                }
            return r;
        }
        static double[] InvRigid(double[] m)
        {
            var r = new double[16];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++) r[i * 4 + j] = m[j * 4 + i];
            for (int i = 0; i < 3; i++)
                r[i * 4 + 3] = -(r[i * 4 + 0] * m[3] + r[i * 4 + 1] * m[7] + r[i * 4 + 2] * m[11]);
            r[15] = 1;
            return r;
        }
        static double[] Tr(double x, double y, double z)
        {
            return new double[] { 1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1 };
        }
        static double[] P(double[] m, double x, double y, double z)
        {
            return new[] { m[0] * x + m[1] * y + m[2] * z + m[3], m[4] * x + m[5] * y + m[6] * z + m[7], m[8] * x + m[9] * y + m[10] * z + m[11] };
        }
        static double[] P(double[] m, Point3d_GL p) { return P(m, p.x, p.y, p.z); }
        static double[] Org(double[] m) { return new[] { m[3], m[7], m[11] }; }
        static double[] Col(double[] m, int c) { return new[] { m[c], m[4 + c], m[8 + c] }; }
        static double[] Sub(double[] a, double[] b) { return new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] }; }
        static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        static double Norm(double[] a) { return Math.Sqrt(Dot(a, a)); }

        static double PointSegDist(double[] p, double[] a, double[] b)
        {
            var ab = Sub(b, a); var ap = Sub(p, a);
            double l2 = Dot(ab, ab);
            double t = l2 > 1e-12 ? Math.Max(0, Math.Min(1, Dot(ap, ab) / l2)) : 0;
            var q = new[] { a[0] + t * ab[0] - p[0], a[1] + t * ab[1] - p[1], a[2] + t * ab[2] - p[2] };
            return Norm(q);
        }

        /// <summary>расстояние между отрезками p1-q1 и p2-q2</summary>
        static double SegSegDist(double[] p1, double[] q1, double[] p2, double[] q2)
        {
            var d1 = Sub(q1, p1); var d2 = Sub(q2, p2); var r = Sub(p1, p2);
            double a = Dot(d1, d1), e = Dot(d2, d2), f = Dot(d2, r);
            double s, t;
            if (a <= 1e-12 && e <= 1e-12) return Norm(r);
            if (a <= 1e-12) { s = 0; t = Math.Max(0, Math.Min(1, f / e)); }
            else
            {
                double c = Dot(d1, r);
                if (e <= 1e-12) { t = 0; s = Math.Max(0, Math.Min(1, -c / a)); }
                else
                {
                    double b = Dot(d1, d2), den = a * e - b * b;
                    s = den > 1e-12 ? Math.Max(0, Math.Min(1, (b * f - c * e) / den)) : 0;
                    t = (b * s + f) / e;
                    if (t < 0) { t = 0; s = Math.Max(0, Math.Min(1, -c / a)); }
                    else if (t > 1) { t = 1; s = Math.Max(0, Math.Min(1, (b - c) / a)); }
                }
            }
            var c1 = new[] { p1[0] + d1[0] * s, p1[1] + d1[1] * s, p1[2] + d1[2] * s };
            var c2 = new[] { p2[0] + d2[0] * t, p2[1] + d2[1] * t, p2[2] + d2[2] * t };
            return Norm(Sub(c1, c2));
        }

        /// <summary>расстояние от точки до блока (box - система блока: начало в центре, оси - оси блока; h - полуразмеры)</summary>
        static double PointBoxDist(double[] p, double[] box_inv, double[] h)
        {
            var q = P(box_inv, p[0], p[1], p[2]);
            double dx = Math.Max(0, Math.Abs(q[0]) - h[0]), dy = Math.Max(0, Math.Abs(q[1]) - h[1]), dz = Math.Max(0, Math.Abs(q[2]) - h[2]);
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>пересекает ли отрезок a-b блок (метод плоскостей в системе блока)</summary>
        static bool SegBox(double[] a, double[] b, double[] box_inv, double[] h)
        {
            var p = P(box_inv, a[0], a[1], a[2]); var q = P(box_inv, b[0], b[1], b[2]);
            double t0 = 0, t1 = 1;
            for (int i = 0; i < 3; i++)
            {
                double d = q[i] - p[i];
                if (Math.Abs(d) < 1e-12) { if (Math.Abs(p[i]) > h[i]) return false; continue; }
                double ta = (-h[i] - p[i]) / d, tb = (h[i] - p[i]) / d;
                if (ta > tb) { var tmp = ta; ta = tb; tb = tmp; }
                t0 = Math.Max(t0, ta); t1 = Math.Min(t1, tb);
                if (t0 > t1) return false;
            }
            return true;
        }

        // ---------- кинематика RC5: те же уточнённые DH, что в RobotFrame.comp_forv_kinem (real_dh) ----------
        static readonly double[][] dh_rc5 = {
            new[]{  0.00000000, 1.56172177,    0.0, 172.5 },
            new[]{ -0.02014240, 0.00994119, -405.0, 156.0 },
            new[]{  0.00979100,-0.00361811, -372.2,-148.5 },
            new[]{ -0.02615264, 1.56906982,    0.0, 139.8 },
            new[]{ -0.02510652,-1.57219749,    0.0, 139.8 },
            new[]{  0.00141263, 0.00000000,    0.0, 139.8 } };

        /// <summary>системы суставов в базе: [0] - база, [6] - фланец</summary>
        static double[][] FkAll(double[] q_rad)
        {
            var res = new double[7][];
            var M = Tr(0, 0, 0);
            res[0] = M;
            for (int i = 0; i < 6; i++)
            {
                double th = q_rad[i] + dh_rc5[i][0], al = dh_rc5[i][1], a = dh_rc5[i][2], d = dh_rc5[i][3];
                double cq = Math.Cos(th), sq = Math.Sin(th), ca = Math.Cos(al), sa = Math.Sin(al);
                var T = new[] { cq, -sq * ca, sq * sa, a * cq, sq, cq * ca, -cq * sa, a * sq, 0, sa, ca, d, 0, 0, 0, 1 };
                M = Mul(M, T);
                res[i + 1] = M;
            }
            return res;
        }

        // ---------- подготовленные данные ----------
        class Ctx
        {
            public PlacementInput inp;
            public double[] model_in_world, world_in_model;
            public double[] mm_world;              // маркер модели в мире
            public double[][] mm_spheres;          // его сферы в мире
            public double[] mm_center, mm_normal;
            public double[] rm_in_flange;
            public double[] box_in_flange, box_h;
            public double[][] cams;
            public Matrix<double> inv_tool;
            public double cos_lim;
            public string model_marker_static_error;   // маркер модели не виден независимо от робота
        }

        static Ctx Prepare(PlacementInput inp)
        {
            var c = new Ctx { inp = inp };
            c.model_in_world = M16(inp.M_model_in_world);
            c.world_in_model = InvRigid(c.model_in_world);
            c.inv_tool = UtilOpenCV.inv(inp.M_tool_in_flange);
            c.cos_lim = Math.Cos(inp.max_view_angle_deg * Math.PI / 180);
            c.cams = new double[inp.cameras.Length][];
            for (int i = 0; i < inp.cameras.Length; i++) c.cams[i] = new[] { inp.cameras[i].x, inp.cameras[i].y, inp.cameras[i].z };
            if (inp.M_model_marker_in_model != null && inp.model_marker_pts != null)
            {
                c.mm_world = Mul(c.model_in_world, M16(inp.M_model_marker_in_model));
                c.mm_spheres = new double[inp.model_marker_pts.Length][];
                c.mm_center = new double[3];
                for (int i = 0; i < c.mm_spheres.Length; i++)
                {
                    c.mm_spheres[i] = P(c.mm_world, inp.model_marker_pts[i]);
                    for (int k = 0; k < 3; k++) c.mm_center[k] += c.mm_spheres[i][k] / c.mm_spheres.Length;
                }
                c.mm_normal = Col(c.mm_world, 2);
                // от робота не зависит: угол на камеры и перекрытие телом
                c.model_marker_static_error = MarkerFacing(c, c.mm_center, c.mm_normal, inp.model_marker_side, "маркер модели");
                if (c.model_marker_static_error == null && inp.body_at_model != null)
                    foreach (var cam in c.cams)
                        foreach (var s in c.mm_spheres)
                            if (RayBody(c, cam, s)) { c.model_marker_static_error = "маркер модели закрыт телом/столом от камеры"; break; }
            }
            if (inp.M_robot_marker_in_flange != null && inp.robot_marker_pts != null) c.rm_in_flange = M16(inp.M_robot_marker_in_flange);
            c.box_in_flange = Mul(M16(inp.M_tool_in_flange), Tr(inp.box_center_in_tool.x, inp.box_center_in_tool.y, inp.box_center_in_tool.z));
            c.box_h = new[] { inp.box_size.x / 2, inp.box_size.y / 2, inp.box_size.z / 2 };
            return c;
        }

        static string MarkerFacing(Ctx c, double[] center, double[] normal, int side, string name)
        {
            foreach (var cam in c.cams)
            {
                var v = Sub(cam, center);
                double n = Norm(v);
                if (n < 1e-6) continue;
                double cs = Dot(v, normal) / n;
                if (side == 0) cs = Math.Abs(cs); else cs *= side;
                if (cs < c.cos_lim)
                    return name + " повёрнут от камеры на " + Math.Round(Math.Acos(Math.Max(-1, Math.Min(1, cs))) * 180 / Math.PI) + " град";
            }
            return null;
        }

        /// <summary>луч камера -> сфера (без последних ray_skip_mm) проходит через тело/стол по КТ</summary>
        static bool RayBody(Ctx c, double[] cam, double[] s)
        {
            var inp = c.inp;
            if (inp.body_at_model == null) return false;
            var a = P(c.world_in_model, cam[0], cam[1], cam[2]);
            var b = P(c.world_in_model, s[0], s[1], s[2]);
            var d = Sub(b, a);
            double len = Norm(d);
            if (len < 1e-6) return false;
            double t_end = Math.Max(0, (len - inp.ray_skip_mm) / len);
            // обрезка по объёму КТ
            double t0 = 0, t1 = t_end;
            if (inp.body_min.x < inp.body_max.x)
            {
                var mn = new[] { inp.body_min.x, inp.body_min.y, inp.body_min.z };
                var mx = new[] { inp.body_max.x, inp.body_max.y, inp.body_max.z };
                for (int i = 0; i < 3; i++)
                {
                    if (Math.Abs(d[i]) < 1e-12) { if (a[i] < mn[i] || a[i] > mx[i]) return false; continue; }
                    double ta = (mn[i] - a[i]) / d[i], tb = (mx[i] - a[i]) / d[i];
                    if (ta > tb) { var tmp = ta; ta = tb; tb = tmp; }
                    t0 = Math.Max(t0, ta); t1 = Math.Min(t1, tb);
                }
                if (t0 > t1) return false;
            }
            double step = 6.0 / len;
            for (double t = t0; t <= t1; t += step)
                if (inp.body_at_model(new Point3d_GL(a[0] + d[0] * t, a[1] + d[1] * t, a[2] + d[2] * t))) return true;
            return false;
        }

        /// <summary>проверка позы робота q (рад) при базе base. 0 - всё в порядке, иначе номер этапа (2..5) и причина</summary>
        static int CheckPose(Ctx c, double[] base_w, double[] q, out double clear, out string why)
        {
            return CheckPose(c, base_w, q, out clear, out why, out double[] hit);
        }

        static int CheckPose(Ctx c, double[] base_w, double[] q, out double clear, out string why, out double[] hit)
        {
            var inp = c.inp;
            clear = double.MaxValue;
            why = null;
            hit = null;
            var F = FkAll(q);
            var J = new double[7][];
            for (int k = 0; k < 7; k++) J[k] = Org(Mul(base_w, F[k]));
            var flange = Mul(base_w, F[6]);
            var box = Mul(flange, c.box_in_flange);
            var box_inv = InvRigid(box);
            double rl = inp.link_radius;

            // 2. звенья и инструмент не задевают маркер модели
            if (c.mm_spheres != null)
                foreach (var s in c.mm_spheres)
                {
                    for (int k = 0; k < 6; k++)
                        if (PointSegDist(s, J[k], J[k + 1]) < rl + inp.sphere_radius + inp.margin) { why = "звено " + (k + 1) + " задевает маркер модели"; return 2; }
                    if (PointBoxDist(s, box_inv, c.box_h) < inp.sphere_radius + inp.margin) { why = "инструмент задевает маркер модели"; return 2; }
                }

            // 3. звенья и инструмент не входят в тело/стол
            if (inp.body_at_model != null)
            {
                double rb = rl + inp.margin;
                for (int k = 0; k < 6; k++)
                {
                    var ax = Sub(J[k + 1], J[k]);
                    double len = Norm(ax);
                    if (len < 1e-6) continue;
                    var u = new[] { ax[0] / len, ax[1] / len, ax[2] / len };
                    var e1 = Math.Abs(u[0]) < 0.9 ? new[] { 0.0, -u[2], u[1] } : new[] { -u[2], 0.0, u[0] };
                    double n1 = Norm(e1); e1 = new[] { e1[0] / n1, e1[1] / n1, e1[2] / n1 };
                    var e2 = new[] { u[1] * e1[2] - u[2] * e1[1], u[2] * e1[0] - u[0] * e1[2], u[0] * e1[1] - u[1] * e1[0] };
                    int ns = Math.Max(2, (int)Math.Ceiling(len / 25));
                    for (int i = 0; i <= ns; i++)
                    {
                        double t = len * i / ns;
                        var p = new[] { J[k][0] + u[0] * t, J[k][1] + u[1] * t, J[k][2] + u[2] * t };
                        for (int a = 0; a < 8; a++)
                        {
                            double ang = a * Math.PI / 4, ca = Math.Cos(ang) * rb, sa = Math.Sin(ang) * rb;
                            var w = new[] { p[0] + e1[0] * ca + e2[0] * sa, p[1] + e1[1] * ca + e2[1] * sa, p[2] + e1[2] * ca + e2[2] * sa };
                            var m = P(c.world_in_model, w[0], w[1], w[2]);
                            if (inp.body_at_model(new Point3d_GL(m[0], m[1], m[2]))) { hit = m; why = "звено " + (k + 1) + " входит в тело/стол (КТ)"; return 3; }
                        }
                    }
                }
                double[] h = { c.box_h[0] + inp.margin, c.box_h[1] + inp.margin, c.box_h[2] + inp.margin };
                for (int f = 0; f < 3; f++)
                    for (int sg = -1; sg <= 1; sg += 2)
                        for (int i = 0; i <= 4; i++)
                            for (int j = 0; j <= 4; j++)
                            {
                                var l = new double[3];
                                int f1 = (f + 1) % 3, f2 = (f + 2) % 3;
                                l[f] = sg * h[f]; l[f1] = -h[f1] + 2 * h[f1] * i / 4; l[f2] = -h[f2] + 2 * h[f2] * j / 4;
                                var w = P(box, l[0], l[1], l[2]);
                                var m = P(c.world_in_model, w[0], w[1], w[2]);
                                if (inp.body_at_model(new Point3d_GL(m[0], m[1], m[2]))) { hit = m; why = "инструмент (блок) входит в тело/стол (КТ)"; return 3; }
                            }
            }

            // 4. маркер модели виден
            if (c.mm_spheres != null)
            {
                if (c.model_marker_static_error != null) { why = c.model_marker_static_error; return 4; }
                string w = RaysBlocked(c, c.mm_spheres, J, box_inv, ref clear, "маркер модели");
                if (w != null) { why = w; return 4; }
            }

            // 5. маркер на фланце виден
            if (c.rm_in_flange != null)
            {
                var rmw = Mul(flange, c.rm_in_flange);
                var sp = new double[inp.robot_marker_pts.Length][];
                var center = new double[3];
                for (int i = 0; i < sp.Length; i++)
                {
                    sp[i] = P(rmw, inp.robot_marker_pts[i]);
                    for (int k = 0; k < 3; k++) center[k] += sp[i][k] / sp.Length;
                }
                string f = MarkerFacing(c, center, Col(rmw, 2), inp.robot_marker_side, "маркер на фланце");
                if (f != null) { why = f; return 5; }
                string w = RaysBlocked(c, sp, J, box_inv, ref clear, "маркер на фланце");
                if (w != null) { why = w; return 5; }
                if (inp.body_at_model != null)
                    foreach (var cam in c.cams)
                        foreach (var s in sp)
                            if (RayBody(c, cam, s)) { why = "маркер на фланце закрыт телом/столом"; return 5; }
            }
            return 0;
        }

        static string RaysBlocked(Ctx c, double[][] spheres, double[][] J, double[] box_inv, ref double clear, string name)
        {
            var inp = c.inp;
            foreach (var cam in c.cams)
                foreach (var s in spheres)
                {
                    var d = Sub(s, cam);
                    double len = Norm(d);
                    if (len < 1e-6) continue;
                    double k = Math.Max(0, (len - inp.ray_skip_mm) / len);
                    var e = new[] { cam[0] + d[0] * k, cam[1] + d[1] * k, cam[2] + d[2] * k };
                    for (int j = 0; j < 6; j++)
                    {
                        double g = SegSegDist(cam, e, J[j], J[j + 1]) - inp.link_radius;
                        if (g < 0) return name + " закрыт звеном " + (j + 1);
                        if (g < clear) clear = g;
                    }
                    if (SegBox(cam, e, box_inv, c.box_h)) return name + " закрыт инструментом";
                }
            return null;
        }

        static Matrix<double> TrM(double x, double y, double z)
        {
            var M = new Matrix<double>(4, 4);
            M[0, 0] = 1; M[1, 1] = 1; M[2, 2] = 1; M[3, 3] = 1;
            M[0, 3] = x; M[1, 3] = y; M[2, 3] = z;
            return M;
        }

        static double JointJump(double[] a, double[] b)
        {
            double m = 0;
            for (int i = 0; i < 6; i++) m = Math.Max(m, Math.Abs(a[i] - b[i]));
            return m * 180 / Math.PI;
        }

        /// <summary>одна цель при одной базе. best = false - до первого подходящего поворота (быстро)</summary>
        static PlacementTargetResult EvalTarget(Ctx c, Matrix<double> M_base_in_world, double[] base_w, int ti, bool best)
        {
            var inp = c.inp;
            var res = new PlacementTargetResult { name = inp.target_names[ti] };
            var Mt = UtilOpenCV.inv(M_base_in_world) * inp.M_model_in_world * inp.targets_in_model[ti];
            double[] offs = { -inp.safe_mm, -inp.safe_mm / 2, inp.depth_mm };
            double[] q_ref = null;
            if (inp.q_ref_deg != null && inp.q_ref_deg.Length >= 6)
            {
                q_ref = new double[6];
                for (int i = 0; i < 6; i++) q_ref[i] = inp.q_ref_deg[i] * Math.PI / 180;
            }
            int best_stage = -1;
            string best_reason = "цель недостижима ни при каком повороте инструмента";
            double[] best_q = null, best_hit = null;
            double best_score = double.MinValue;
            foreach (var turn in inp.turns)
                for (double th = 0; th < 360 - 1e-9; th += inp.theta_step_deg)
                {
                    double[] q_prev = q_ref;
                    double[] q_first = null, q_last = null;
                    double clear = double.MaxValue;
                    int stage = 0;
                    string why = null;
                    double[] q_bad = null, hit_bad = null;
                    foreach (var off in offs)
                    {
                        var M = NavigTargetPlanner.FlangeFor(Mt, c.inv_tool, th, off);
                        var q = NavigTargetPlanner.Ik(M, turn, q_prev, out string err);
                        if (q == null) { stage = 1; why = "недостижима (" + Math.Round(off) + " мм от входа): " + err; break; }
                        if (q_last != null && JointJump(q, q_last) > inp.max_joint_step_deg) { stage = 1; why = "на оси резкий поворот суставов (особое положение)"; break; }
                        int st = CheckPose(c, base_w, q, out double cl, out string w, out double[] hit);
                        if (st != 0)
                        {
                            stage = st; q_bad = q; hit_bad = hit;
                            why = w + " (" + Math.Round(off) + " мм от входа)";
                            if (hit != null) why += string.Format(CultureInfo.InvariantCulture, ", точка КТ {0:0}; {1:0}; {2:0}", hit[0], hit[1], hit[2]);
                            break;
                        }
                        clear = Math.Min(clear, cl);
                        if (q_first == null) q_first = q;
                        q_last = q;
                        q_prev = q;
                    }
                    if (why == null)
                    {
                        // подходит: при best - лучший зазор, при равенстве - ближе к текущей позе
                        double cost = 0;
                        if (q_ref != null) cost = JointJump(q_first, q_ref);
                        double score = (clear == double.MaxValue ? 1e6 : clear) - 0.1 * cost;
                        if (!res.ok || score > best_score)
                        {
                            res.ok = true; res.reason = null; res.theta_deg = th; res.turn = turn;
                            res.q_approach_rad = q_first; res.q_target_rad = q_last;
                            res.clearance_mm = clear == double.MaxValue ? double.NaN : clear;
                            best_score = score;
                        }
                        if (!best) return res;
                    }
                    else if (!res.ok && stage > best_stage) { best_stage = stage; best_reason = why; best_q = q_bad ?? q_last; best_hit = hit_bad; }
                }
            if (!res.ok) { res.reason = best_reason; res.q_fail_rad = best_q; res.hit_model = best_hit; }
            return res;
        }

        /// <summary>все цели при одной базе</summary>
        public static PlacementResult Evaluate(PlacementInput inp, Matrix<double> M_base_in_world, bool best = true)
        {
            var err = Check(inp);
            if (err != null) return new PlacementResult { error = err, M_base_in_world = M_base_in_world };
            return EvaluateCtx(Prepare(inp), M_base_in_world, best, -1);
        }

        static PlacementResult EvaluateCtx(Ctx c, Matrix<double> M_base_in_world, bool best, int need_ok)
        {
            var r = new PlacementResult { M_base_in_world = M_base_in_world };
            var base_w = M16(M_base_in_world);
            double minc = double.MaxValue;
            int n = c.inp.targets_in_model.Count;
            for (int i = 0; i < n; i++)
            {
                var t = EvalTarget(c, M_base_in_world, base_w, i, best);
                r.targets.Add(t);
                if (t.ok) { r.n_ok++; if (!double.IsNaN(t.clearance_mm)) minc = Math.Min(minc, t.clearance_mm); }
                // уже не догнать лучший вариант - дальше не считаем
                if (need_ok >= 0 && r.n_ok + (n - 1 - i) < need_ok) { r.n_ok = -1; return r; }
            }
            r.min_clearance = minc == double.MaxValue ? double.NaN : minc;
            return r;
        }

        /// <summary>
        /// проверка одной позы робота (углы в радианах) при заданной базе: null - всё в порядке, иначе причина.
        /// Для выбора поворота инструмента при исполнении (NavigTargetPlanner.Plan): цели в inp не нужны.
        /// </summary>
        public static Func<double[], string> MakePoseChecker(PlacementInput inp, Matrix<double> M_base_in_world)
        {
            if (inp == null || inp.M_model_in_world == null || inp.M_tool_in_flange == null || M_base_in_world == null || inp.cameras == null || inp.cameras.Length == 0) return null;
            var c = Prepare(inp);
            var base_w = M16(M_base_in_world);
            return q => CheckPose(c, base_w, q, out double cl, out string why) == 0 ? null : why;
        }

        static string Check(PlacementInput inp)
        {
            if (inp.targets_in_model == null || inp.targets_in_model.Count == 0) return "нет целей";
            if (inp.M_model_in_world == null) return "нет позы модели в системе камер (маркер модели ещё не был виден после регистрации)";
            if (inp.M_base_in_world == null) return "нет позы базы робота (hand-eye)";
            if (inp.M_tool_in_flange == null) return "не задан инструмент";
            if (inp.cameras == null || inp.cameras.Length == 0) return "не заданы камеры";
            return null;
        }

        /// <summary>
        /// перебор сдвигов базы. Результаты отсортированы: больше достижимых целей, больше зазор, меньше сдвиг.
        /// Первые top - с выбором лучшего поворота для каждой цели. progress - доля 0..1.
        /// </summary>
        public static List<PlacementResult> Search(PlacementInput inp, Action<double> progress, CancellationToken ct, int top = 5)
        {
            var list = new List<PlacementResult>();
            var err = Check(inp);
            if (err != null) { list.Add(new PlacementResult { error = err }); return list; }
            var c = Prepare(inp);
            var offs = new List<double[]>();
            double st = Math.Max(10, inp.step), stz = Math.Max(10, inp.step_z);
            for (double z = -inp.range_z; z <= inp.range_z + 1e-9; z += stz)
                for (double x = -inp.range_x; x <= inp.range_x + 1e-9; x += st)
                    for (double y = -inp.range_y; y <= inp.range_y + 1e-9; y += st)
                        offs.Add(new[] { x, y, z });
            // текущее положение - первым, ближние - раньше (быстрее находится хороший вариант для отсечения)
            offs.Sort((a, b) => (a[0] * a[0] + a[1] * a[1] + a[2] * a[2]).CompareTo(b[0] * b[0] + b[1] * b[1] + b[2] * b[2]));
            int best_n = -1;
            for (int i = 0; i < offs.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var o = offs[i];
                var Mb = inp.M_base_in_world * TrM(o[0], o[1], o[2]);
                var r = EvaluateCtx(c, Mb, false, best_n);
                r.dx = o[0]; r.dy = o[1]; r.dz = o[2];
                if (r.n_ok >= 0)
                {
                    list.Add(r);
                    if (r.n_ok > best_n) best_n = r.n_ok;
                }
                progress?.Invoke((i + 1.0) / offs.Count);
            }
            list.Sort((a, b) =>
            {
                int k = b.n_ok.CompareTo(a.n_ok);
                if (k != 0) return k;
                double da = a.dx * a.dx + a.dy * a.dy + a.dz * a.dz, db = b.dx * b.dx + b.dy * b.dy + b.dz * b.dz;
                return da.CompareTo(db);
            });
            // уточнение лучших: зазоры при лучшем повороте каждой цели
            var refined = new List<PlacementResult>();
            for (int i = 0; i < Math.Min(top * 3, list.Count) && !ct.IsCancellationRequested; i++)
            {
                if (list[i].n_ok < list[0].n_ok) break;
                var r = EvaluateCtx(c, list[i].M_base_in_world, true, -1);
                r.dx = list[i].dx; r.dy = list[i].dy; r.dz = list[i].dz;
                refined.Add(r);
            }
            refined.Sort((a, b) =>
            {
                int k = b.n_ok.CompareTo(a.n_ok);
                if (k != 0) return k;
                double ca = double.IsNaN(a.min_clearance) ? 1e6 : a.min_clearance, cb = double.IsNaN(b.min_clearance) ? 1e6 : b.min_clearance;
                if (Math.Abs(ca - cb) > 10) return cb.CompareTo(ca);
                double da = a.dx * a.dx + a.dy * a.dy + a.dz * a.dz, db = b.dx * b.dx + b.dy * b.dy + b.dz * b.dz;
                return da.CompareTo(db);
            });
            if (refined.Count > top) refined.RemoveRange(top, refined.Count - top);
            return refined;
        }

        // ---------- матрица <-> строка "x; y; z; rx; ry; rz" (мм, рад, как инструмент RC5) или 16 чисел построчно ----------
        public static Matrix<double> ParseMatrix(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parts = text.Replace(',', '.').Split(new[] { ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 6) return NavigTargetPlanner.ParseTool(string.Join(";", parts));
            if (parts.Length != 16) return null;
            var M = new Matrix<double>(4, 4);
            for (int i = 0; i < 16; i++)
            {
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return null;
                M[i / 4, i % 4] = v;
            }
            return M;
        }

        public static string MatrixToText(Matrix<double> M)
        {
            if (M == null) return "";
            var f = new RobotFrame(M, RobotFrame.RobotType.RC5);
            var ci = CultureInfo.InvariantCulture;
            var s = string.Format(ci, "{0:0.###}; {1:0.###}; {2:0.###}; {3:0.######}; {4:0.######}; {5:0.######}", f.X, f.Y, f.Z, f.A, f.B, f.C);
            var back = ParseMatrix(s);
            if (back != null)
            {
                double e = 0;
                for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) e = Math.Max(e, Math.Abs(back[i, j] - M[i, j]) * (j == 3 ? 0.01 : 1));
                if (e < 1e-4) return s;
            }
            // углы не восстановились (особый случай поворота) - 16 чисел
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 16; i++) sb.Append((i > 0 ? "; " : "") + M[i / 4, i % 4].ToString("0.######", ci));
            return sb.ToString();
        }
    }
}

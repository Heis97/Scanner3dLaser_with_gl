using Emgu.CV;
using System;
using System.Globalization;

namespace opengl3
{
    /// <summary>
    /// План подхода инструмента робота к цели по её оси.
    ///
    /// Цель (NavigTarget): начало - точка входа, ось Z - направление вглубь.
    /// Инструмент: M_tool_in_flange - система кончика инструмента во фланце, ось Z инструмента - его ось
    /// (направлена от фланца к кончику). Инструмент симметричен относительно своей оси, поэтому поворот вокруг
    /// оси цели (theta) свободен: перебираем его и берём тот, при котором робот меньше всего поворачивает суставы
    /// от текущей позы, и вся прямая "подход -> цель" решается обратной кинематикой без скачков.
    ///
    ///   инструмент в базе (цель)   = M_target_in_base * Rz(theta) * Tz(depth)
    ///   инструмент в базе (подход) = M_target_in_base * Rz(theta) * Tz(-safe)
    ///   фланец в базе               = инструмент в базе * inv(M_tool_in_flange)
    /// </summary>
    public class TargetPlan
    {
        public string name;
        public Matrix<double> M_target_in_base;
        public double theta_deg;
        public double safe_mm, depth_mm;
        public Matrix<double> M_flange_approach, M_flange_target;
        public double[] q_approach_rad, q_target_rad;
        public int turn = -1;
        public double cost_deg;
        /// <summary>отклонение поворота инструмента вокруг оси от желаемого (ось X инструмента), град; -1 - желаемый не задан</summary>
        public double orient_deg = -1;
        public string error;
        public bool ok => error == null;

        public string q_approach_str => q_approach_rad == null ? "" : NavigRobotClient.pose_to_str(q_approach_rad, true);
        public string q_target_str => q_target_rad == null ? "" : NavigRobotClient.pose_to_str(q_target_rad, true);
    }

    public static class NavigTargetPlanner
    {
        /// <summary>безопасное расстояние от точки входа вдоль оси цели (наружу), мм</summary>
        public static double SafeDistMm = 150;
        /// <summary>шаг перебора свободного угла, градусы (затем уточняется с шагом 1)</summary>
        public static double ThetaStepDeg = 10;
        /// <summary>шаг проверки прямой "подход -> цель", мм</summary>
        public static double LineStepMm = 2;
        /// <summary>предельное изменение сустава между соседними точками прямой, градусы (защита от особых положений)</summary>
        public static double MaxJointStepDeg = 8;
        /// <summary>допуск решения обратной кинематики</summary>
        public static double IkTolMm = 0.5, IkTolDeg = 0.5;

        /// <summary>инструмент по умолчанию: кончик в 150 мм по оси Z фланца, ось инструмента = ось Z фланца</summary>
        public const string DefaultToolText = "70.45; -74.15; 5.53; 1.59796; 0.74864; 0";

        /// <summary>"x; y; z; rx; ry; rz" (мм, радианы, как RobotFrame RC5) -> матрица инструмента во фланце</summary>
        public static Matrix<double> ParseTool(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parts = text.Replace(',', '.').Split(new[] { ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 6) return null;
            var v = new double[6];
            for (int i = 0; i < 6; i++)
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i])) return null;
            return new RobotFrame(v[0], v[1], v[2], v[3], v[4], v[5], 0, 0, 0, RobotFrame.RobotType.RC5).getMatrix();
        }

        /// <summary>
        /// план подхода. q_ref_deg - текущие углы робота (градусы); null - робот не подключён,
        /// тогда перебираются все конфигурации и берётся та, где суставы ближе к нулю.
        /// </summary>
        /// <param name="pose_check">дополнительная проверка поз подхода и цели (углы, рад): null - подходит, иначе причина
        /// (например, видимость маркеров - RobotPlacementPlanner.MakePoseChecker)</param>
        /// <param name="M_tool_pref_in_base">желаемая ориентация инструмента в базе (например текущая): поворот вокруг оси
        /// выбирается так, чтобы ось X инструмента была к ней ближе всего; null - по наименьшему повороту суставов</param>
        /// <param name="theta_fixed_deg">заданный поворот вокруг оси цели, град; null - перебор</param>
        public static TargetPlan Plan(string name, Matrix<double> M_target_in_base, Matrix<double> M_tool_in_flange,
            double[] q_ref_deg, double safe_mm, double depth_mm = 0, Func<double[], string> pose_check = null,
            Matrix<double> M_tool_pref_in_base = null, double? theta_fixed_deg = null)
        {
            var plan = new TargetPlan { name = name, M_target_in_base = M_target_in_base, safe_mm = safe_mm, depth_mm = depth_mm };
            if (M_target_in_base == null) { plan.error = "нет позы цели в базе робота (регистрация, маркер не виден или нет hand-eye)"; return plan; }
            if (M_tool_in_flange == null) { plan.error = "не задана матрица инструмента"; return plan; }

            double[] q_ref = null;
            int[] turns;
            if (q_ref_deg != null && q_ref_deg.Length >= 6)
            {
                q_ref = new double[6];
                for (int i = 0; i < 6; i++) q_ref[i] = q_ref_deg[i] * Math.PI / 180;
                int t = RobotFrame.get_current_turn(q_ref_deg, RobotFrame.RobotType.RC5, false);
                if (t < 0) { plan.error = "не удалось определить конфигурацию робота по текущей позе"; return plan; }
                turns = new[] { t };
            }
            else turns = new[] { 0, 1, 2, 3, 4, 5, 6, 7 };

            var inv_tool = UtilOpenCV.inv(M_tool_in_flange);
            // грубый перебор: только точка подхода (быстро), затем полная проверка прямой у лучших по стоимости
            var cands = new System.Collections.Generic.List<TargetPlan>();
            string last_err = "нет решения";
            // ключ выбора: по наименьшему повороту суставов или по близости к желаемой ориентации инструмента
            Func<TargetPlan, double> key = p =>
            {
                if (M_tool_pref_in_base == null) return p.cost_deg;
                p.orient_deg = OrientDeg(p.M_flange_approach * M_tool_in_flange, M_tool_pref_in_base);
                return p.orient_deg + 0.05 * p.cost_deg;
            };
            foreach (var turn in turns)
            {
                if (theta_fixed_deg != null)
                {
                    var p = TryTheta(plan, theta_fixed_deg.Value, turn, inv_tool, q_ref, false, out string err);
                    if (p == null) last_err = err; else cands.Add(p);
                    continue;
                }
                for (double th = 0; th < 360; th += ThetaStepDeg)
                {
                    var p = TryTheta(plan, th, turn, inv_tool, q_ref, false, out string err);
                    if (p == null) last_err = err; else cands.Add(p);
                }
            }
            foreach (var c in cands) key(c);
            cands.Sort((a, b) => key(a).CompareTo(key(b)));
            TargetPlan best = null;
            foreach (var c in cands)
            {
                var p = TryTheta(plan, c.theta_deg, c.turn, inv_tool, q_ref, true, out string err, pose_check);
                if (p != null) { best = p; break; }
                last_err = err;
            }
            if (best == null)
            {
                plan.error = (theta_fixed_deg != null ? "цель недостижима при заданном повороте " + theta_fixed_deg.Value + " град: "
                                                       : "цель недостижима ни при каком повороте инструмента вокруг оси: ") + last_err;
                return plan;
            }
            key(best);
            if (theta_fixed_deg != null) return best;

            // уточнение вокруг лучшего угла с шагом 1 градус
            var center = best.theta_deg;
            for (double th = center - ThetaStepDeg + 1; th < center + ThetaStepDeg; th += 1)
            {
                if (Math.Abs(th - center) < 1e-9) continue;
                var quick = TryTheta(plan, th, best.turn, inv_tool, q_ref, false, out string e1);
                if (quick == null || key(quick) >= key(best)) continue;
                var p = TryTheta(plan, th, best.turn, inv_tool, q_ref, true, out string e2, pose_check);
                if (p != null) { key(p); best = p; }
            }
            return best;
        }

        /// <summary>угол между осями X инструмента (желаемую ось X - в плоскость, перпендикулярную оси сверления), град</summary>
        public static double OrientDeg(Matrix<double> M_tool, Matrix<double> M_pref)
        {
            double zx = M_tool[0, 2], zy = M_tool[1, 2], zz = M_tool[2, 2];
            double px = M_pref[0, 0], py = M_pref[1, 0], pz = M_pref[2, 0];
            double d = px * zx + py * zy + pz * zz;
            px -= d * zx; py -= d * zy; pz -= d * zz;
            double n = Math.Sqrt(px * px + py * py + pz * pz);
            if (n < 1e-6) return 0;     // желаемая ось X вдоль оси сверления - любой поворот одинаков
            double c = (M_tool[0, 0] * px + M_tool[1, 0] * py + M_tool[2, 0] * pz) / n;
            return Math.Acos(Math.Max(-1, Math.Min(1, c))) * 180 / Math.PI;
        }

        /// <summary>фланец для заданного угла и смещения вдоль оси цели (offset > 0 - вглубь, < 0 - наружу)</summary>
        public static Matrix<double> FlangeFor(Matrix<double> M_target_in_base, Matrix<double> inv_tool, double theta_deg, double offset_mm)
        {
            return M_target_in_base * RzTz(theta_deg, offset_mm) * inv_tool;
        }

        /// <summary>
        /// то же со сдвигом кончика поперёк оси: dx, dy - по осям X, Y инструмента (после поворота theta), мм.
        /// Ось сверления остаётся параллельной оси цели.
        /// </summary>
        public static Matrix<double> FlangeForXY(Matrix<double> M_target_in_base, Matrix<double> inv_tool, double theta_deg, double offset_mm, double dx, double dy)
        {
            var S = new Matrix<double>(4, 4);
            S[0, 0] = 1; S[1, 1] = 1; S[2, 2] = 1; S[3, 3] = 1;
            S[0, 3] = dx; S[1, 3] = dy;
            return M_target_in_base * RzTz(theta_deg, offset_mm) * S * inv_tool;
        }

        static TargetPlan TryTheta(TargetPlan src, double theta, int turn, Matrix<double> inv_tool, double[] q_ref, bool check_line, out string err,
            Func<double[], string> pose_check = null)
        {
            err = null;
            var M_app = FlangeFor(src.M_target_in_base, inv_tool, theta, -src.safe_mm);
            var q_app = Ik(M_app, turn, q_ref, out err);
            if (q_app == null) { err = "подход: " + err; return null; }

            // прямая подход -> цель: все точки достижимы, без скачков суставов (при check_line = false - только конечная точка)
            double len = src.safe_mm + src.depth_mm;
            int n = check_line ? Math.Max(1, (int)Math.Ceiling(len / LineStepMm)) : 1;
            var q_prev = q_app;
            Matrix<double> M_tgt = M_app;
            for (int k = 1; k <= n; k++)
            {
                double off = -src.safe_mm + len * k / n;
                var M = FlangeFor(src.M_target_in_base, inv_tool, theta, off);
                var q = Ik(M, turn, q_prev, out err);
                if (q == null) { err = "на прямой к цели (" + Math.Round(off, 1) + " мм): " + err; return null; }
                for (int i = 0; i < 6 && check_line; i++)
                {
                    if (Math.Abs(q[i] - q_prev[i]) * 180 / Math.PI > MaxJointStepDeg)
                    {
                        err = "на прямой к цели сустав " + (i + 1) + " резко поворачивается (особое положение)";
                        return null;
                    }
                }
                q_prev = q;
                M_tgt = M;
            }

            if (check_line && pose_check != null)
            {
                var w = pose_check(q_app);
                if (w == null) w = pose_check(q_prev);
                if (w != null) { err = w; return null; }
            }

            double cost = 0;
            for (int i = 0; i < 6; i++)
            {
                double d = q_ref != null ? Math.Abs(q_app[i] - q_ref[i]) : Math.Abs(q_app[i]);
                cost = Math.Max(cost, d * 180 / Math.PI);
            }
            var th = theta % 360; if (th < 0) th += 360;
            return new TargetPlan
            {
                name = src.name, M_target_in_base = src.M_target_in_base, safe_mm = src.safe_mm, depth_mm = src.depth_mm,
                theta_deg = th, turn = turn, cost_deg = cost,
                M_flange_approach = M_app, M_flange_target = M_tgt,
                q_approach_rad = q_app, q_target_rad = q_prev
            };
        }

        /// <summary>обратная кинематика с проверкой; углы приводятся к ближайшим к q_near (без скачков на 360)</summary>
        public static double[] Ik(Matrix<double> M_flange_in_base, int turn, double[] q_near, out string err)
        {
            err = null;
            double[] q;
            try
            {
                var posrob = new RobotFrame(M_flange_in_base, RobotFrame.RobotType.RC5).frame;
                q = RobotFrame.comp_inv_kinem_priv_rc5_real(posrob, turn);
            }
            catch (Exception ex) { err = "ошибка обратной кинематики: " + ex.Message; return null; }
            if (q == null || q.Length < 6) { err = "нет решения обратной кинематики"; return null; }
            for (int i = 0; i < 6; i++)
                if (double.IsNaN(q[i]) || double.IsInfinity(q[i])) { err = "точка недостижима"; return null; }
            if (q_near != null)
                for (int i = 0; i < 6; i++)
                {
                    while (q[i] - q_near[i] > Math.PI) q[i] -= 2 * Math.PI;
                    while (q[i] - q_near[i] < -Math.PI) q[i] += 2 * Math.PI;
                }

            // решение должно давать именно этот фланец
            var pos = RobotFrame.comp_forv_kinem(q, 6, true, RobotFrame.RobotType.RC5);
            var Mq = (pos.m != null && pos.m.Rows == 4) ? pos.m : RobotFrame.getMatrixPos(pos, RobotFrame.RobotType.RC5);
            double dp = 0;
            for (int r = 0; r < 3; r++) dp += Math.Pow(Mq[r, 3] - M_flange_in_base[r, 3], 2);
            dp = Math.Sqrt(dp);
            double tr = 0;   // след R_q^T * R
            for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) tr += Mq[r, c] * M_flange_in_base[r, c];
            double da = Math.Acos(Math.Max(-1, Math.Min(1, (tr - 1) / 2))) * 180 / Math.PI;
            if (dp > IkTolMm || da > IkTolDeg)
            {
                err = "точка недостижима (ошибка решения " + Math.Round(dp, 2) + " мм, " + Math.Round(da, 2) + " град)";
                return null;
            }
            return q;
        }

        /// <summary>поворот вокруг Z на theta и сдвиг вдоль Z на dz</summary>
        public static Matrix<double> RzTz(double theta_deg, double dz)
        {
            double a = theta_deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            var M = new Matrix<double>(4, 4);
            M[0, 0] = c; M[0, 1] = -s;
            M[1, 0] = s; M[1, 1] = c;
            M[2, 2] = 1; M[2, 3] = dz;
            M[3, 3] = 1;
            return M;
        }
    }
}

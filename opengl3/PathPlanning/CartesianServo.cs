using Emgu.CV;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace opengl3
{
    /// <summary>
    /// Плавное ведение фланца робота RC5 к цели по прямой в декартовом пространстве (режим servo на роботе).
    ///
    /// Отдельный поток с периодом PeriodMs сдвигает уставку фланца к цели: положение - по прямой,
    /// ориентация - поворотом по кратчайшему пути; линейная и угловая скорость и ускорение ограничены,
    /// положение и ориентация приходят к цели одновременно. Каждая уставка переводится в углы обратной
    /// кинематикой (comp_inv_kinem_priv_rc5_real, конфигурация определяется по текущей позе робота при старте)
    /// и отправляется роботу командой "pose". Цель и скорость можно менять в любой момент, в том числе во время движения.
    ///
    /// Защита: точка не отправляется и движение останавливается, если обратная кинематика не сходится с целью,
    /// или если какой-то сустав за один шаг должен повернуться больше чем на MaxJointSpeedDeg * период
    /// (близость особого положения или смена конфигурации).
    /// </summary>
    public class CartesianServo
    {
        // ---------- параметры (можно менять во время движения) ----------
        /// <summary>линейная скорость фланца при SpeedScale = 1, мм/с</summary>
        public double LinSpeed = 150;
        /// <summary>линейное ускорение при SpeedScale = 1, мм/с^2</summary>
        public double LinAccel = 1000;
        /// <summary>угловая скорость при SpeedScale = 1, град/с</summary>
        public double AngSpeedDeg = 60;
        /// <summary>угловое ускорение при SpeedScale = 1, град/с^2</summary>
        public double AngAccelDeg = 300;
        /// <summary>скорость реакции, доля от скоростей и ускорений выше (0.01..1)</summary>
        public double SpeedScale = 0.5;
        /// <summary>
        /// жёсткий режим: уставка сразу равна цели (без ограничения скорости и ускорения).
        /// Остаются защиты: проверка обратной кинематики и MaxJointSpeedDeg (скачок сустава - остановка).
        /// </summary>
        public bool Direct = false;
        /// <summary>
        /// в жёстком режиме: предельный шаг сустава за период, град. Больше - это смена конфигурации или особое
        /// положение, остановка. Меньшие шаги отправляются как есть: скорость ограничивает робот (servo_direct_vmax).
        /// </summary>
        public double DirectMaxStepDeg = 15;
        /// <summary>период отправки поз роботу, мс</summary>
        public int PeriodMs = 10;
        /// <summary>предельная скорость сустава, град/с: если для следующей точки нужно больше - остановка</summary>
        public double MaxJointSpeedDeg = 150;
        /// <summary>допустимое расхождение решения обратной кинематики с уставкой: мм и градусы</summary>
        public double IkTolMm = 0.5, IkTolDeg = 0.5;

        /// <summary>причина последней аварийной остановки (null - не было)</summary>
        public string LastError { get; private set; }
        public bool IsRunning => running;
        /// <summary>вызывается из потока отправки при остановке по ошибке (текст причины)</summary>
        public event Action<string> Stopped;

        readonly NavigRobotClient robot;
        readonly object lk = new object();
        Thread thread;
        volatile bool running;
        int turn = -1;

        // уставка (то, что уже отправлено) и её скорости
        double[] p = new double[3];
        double[,] R = Eye3();
        double[] v = new double[3];   // мм/с
        double[] w = new double[3];   // рад/с, в осях основания
        // цель
        double[] pt = new double[3];
        double[,] Rt = Eye3();
        double[] q_last;              // последние отправленные углы, рад

        public CartesianServo(NavigRobotClient robot)
        {
            this.robot = robot;
        }

        /// <summary>
        /// Запуск: уставка и цель = текущее положение фланца по фактическим углам робота (градусы).
        /// Робот должен быть уже в режиме servo.
        /// </summary>
        public bool Start(double[] q_actual_deg)
        {
            Stop();
            LastError = null;
            if (q_actual_deg == null || q_actual_deg.Length < 6) return Fail("нет текущей позы робота");

            turn = RobotFrame.get_current_turn(q_actual_deg, RobotFrame.RobotType.RC5, false);
            if (turn < 0) return Fail("не удалось определить конфигурацию робота по текущей позе");

            var q = new double[6];
            for (int i = 0; i < 6; i++) q[i] = q_actual_deg[i] * Math.PI / 180;
            var M = Fk(q);
            lock (lk)
            {
                FromMatrix(M, p, R);
                Array.Copy(p, pt, 3);
                Rt = (double[,])R.Clone();
                Array.Clear(v, 0, 3);
                Array.Clear(w, 0, 3);
                q_last = q;
            }

            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "CartesianServo", Priority = ThreadPriority.AboveNormal };
            thread.Start();
            return true;
        }

        /// <summary>остановить отправку; робот доедет до последней отправленной позы своим ограничителем суставов</summary>
        public void Stop()
        {
            running = false;
            if (thread != null && thread != Thread.CurrentThread) thread.Join(1000);
            thread = null;
        }

        /// <summary>цель - положение фланца в системе основания (мм, углы как в RobotFrame для RC5)</summary>
        public void SetTarget(PositionRob target)
        {
            SetTarget(RobotFrame.getMatrixPos(target, RobotFrame.RobotType.RC5));
        }

        /// <summary>цель - матрица 4x4 фланца в системе основания, мм</summary>
        public void SetTarget(Matrix<double> M_flange_in_base)
        {
            lock (lk)
            {
                FromMatrix(M_flange_in_base, pt, Rt);
            }
        }

        /// <summary>текущая уставка (то, куда сейчас ведётся фланец), матрица 4x4</summary>
        public Matrix<double> GetSetpoint()
        {
            lock (lk) return ToMatrix(p, R);
        }

        /// <summary>true - уставка ещё движется или не дошла до цели</summary>
        public bool IsMoving
        {
            get
            {
                lock (lk)
                {
                    return Norm(v) > 1e-6 || Norm(w) > 1e-9 || Dist(p, pt) > 1e-3 || Norm(LogR(Mul(Rt, T(R)))) > 1e-6;
                }
            }
        }

        // ---------- поток ----------
        void Loop()
        {
            var sw = Stopwatch.StartNew();
            double t_prev = sw.Elapsed.TotalSeconds;
            double next = t_prev;
            while (running)
            {
                double now = sw.Elapsed.TotalSeconds;
                double period = PeriodMs / 1000.0;
                // фактический шаг времени (Windows может проспать), но в разумных пределах
                double dt = Math.Min(Math.Max(now - t_prev, 0.5 * period), 2 * period);
                t_prev = now;

                Matrix<double> M_cmd;
                lock (lk)
                {
                    StepLocked(dt);
                    M_cmd = ToMatrix(p, R);
                }

                string err;
                var q = SolveIk(M_cmd, out err);
                if (q == null) { Abort(err); break; }

                if (!robot.IsConnected) { Abort("нет соединения с роботом"); break; }
                try
                {
                    robot.SendAsync(PoseMessage(q)).Wait(500);
                }
                catch (Exception ex)
                {
                    Abort("ошибка отправки: " + ex.Message);
                    break;
                }
                q_last = q;

                next += period;
                double sleep = next - sw.Elapsed.TotalSeconds;
                if (sleep > 0) Thread.Sleep(TimeSpan.FromSeconds(sleep));
                else next = sw.Elapsed.TotalSeconds;   // отстали - не догоняем пачкой
            }
        }

        bool Fail(string msg)
        {
            LastError = msg;
            Console.WriteLine("CartesianServo: " + msg);
            return false;
        }

        void Abort(string msg)
        {
            running = false;
            Fail(msg);
            lock (lk)
            {
                // цель = место остановки, скорости обнулены: после повторного Start движение начнётся заново
                Array.Copy(p, pt, 3);
                Rt = (double[,])R.Clone();
                Array.Clear(v, 0, 3);
                Array.Clear(w, 0, 3);
            }
            Stopped?.Invoke(msg);
        }

        // ---------- шаг ограничителя ----------
        void StepLocked(double dt)
        {
            if (Direct)
            {
                Array.Copy(pt, p, 3);
                R = (double[,])Rt.Clone();
                Array.Clear(v, 0, 3);
                Array.Clear(w, 0, 3);
                return;
            }
            double s = Math.Min(Math.Max(SpeedScale, 0.01), 1.0);
            double vl = LinSpeed * s, al = LinAccel * s;
            double wl = AngSpeedDeg * Math.PI / 180 * s, wal = AngAccelDeg * Math.PI / 180 * s;

            var ep = Sub(pt, p);
            double dp = Norm(ep);
            var er = LogR(Mul(Rt, T(R)));   // поворот, который осталось сделать (в осях основания)
            double dr = Norm(er);

            // синхронизация: положение и ориентация идут подобными профилями и приходят одновременно
            double tp = vl > 0 ? dp / vl : 0, tr = wl > 0 ? dr / wl : 0;
            double tm = Math.Max(tp, tr);
            double kp = tm > 1e-12 ? tp / tm : 0, kr = tm > 1e-12 ? tr / tm : 0;

            var vd = new double[3];
            if (dp > 1e-12) { double m = Math.Min(vl * kp, Brake(al * kp, dp, dt)) / dp; for (int i = 0; i < 3; i++) vd[i] = ep[i] * m; }
            var wd = new double[3];
            if (dr > 1e-12) { double m = Math.Min(wl * kr, Brake(wal * kr, dr, dt)) / dr; for (int i = 0; i < 3; i++) wd[i] = er[i] * m; }

            // ускорение ограничено полным значением: при смене цели на ходу всегда можно затормозить
            ClampAdd(v, Sub(vd, v), al * dt);
            ClampAdd(w, Sub(wd, w), wal * dt);

            for (int i = 0; i < 3; i++) p[i] += v[i] * dt;
            var wdt = new double[3];
            for (int i = 0; i < 3; i++) wdt[i] = w[i] * dt;
            R = Mul(ExpR(wdt), R);
            R = Orthonormalize(R);

            // доехали - ставим точно в цель
            if (Dist(p, pt) < 1e-6 && Norm(v) <= al * dt) { Array.Copy(pt, p, 3); Array.Clear(v, 0, 3); }
            if (Norm(LogR(Mul(Rt, T(R)))) < 1e-9 && Norm(w) <= wal * dt) { R = (double[,])Rt.Clone(); Array.Clear(w, 0, 3); }
        }

        /// <summary>скорость, с которой ещё можно остановиться ровно через e при ускорении a (дискретная форма)</summary>
        static double Brake(double a, double e, double dt)
        {
            if (a <= 1e-12) return 0;
            double ad = a * dt;
            return ad * (Math.Sqrt(0.25 + 2.0 * e / (ad * dt)) - 0.5);
        }

        static void ClampAdd(double[] x, double[] dx, double max)
        {
            double n = Norm(dx);
            double k = n > max && n > 0 ? max / n : 1;
            for (int i = 0; i < 3; i++) x[i] += dx[i] * k;
        }

        // ---------- кинематика ----------
        static Matrix<double> Fk(double[] q_rad)
        {
            var pos = RobotFrame.comp_forv_kinem(q_rad, 6, true, RobotFrame.RobotType.RC5);
            if (pos.m != null && pos.m.Rows == 4 && pos.m.Cols == 4) return pos.m;
            return RobotFrame.getMatrixPos(pos, RobotFrame.RobotType.RC5);
        }

        double[] SolveIk(Matrix<double> M, out string err)
        {
            err = null;
            double[] q;
            try
            {
                var posrob = new RobotFrame(M, RobotFrame.RobotType.RC5).frame;
                q = RobotFrame.comp_inv_kinem_priv_rc5_real(posrob, turn);
            }
            catch (Exception ex)
            {
                err = "ошибка обратной кинематики: " + ex.Message;
                return null;
            }
            if (q == null || q.Length < 6) { err = "нет решения обратной кинематики"; return null; }
            for (int i = 0; i < 6; i++)
            {
                if (double.IsNaN(q[i]) || double.IsInfinity(q[i])) { err = "точка недостижима (обратная кинематика)"; return null; }
            }

            // угол сустава выбираем ближайшим к предыдущему (без скачков на 360 градусов)
            if (q_last != null)
            {
                for (int i = 0; i < 6; i++)
                {
                    while (q[i] - q_last[i] > Math.PI) q[i] -= 2 * Math.PI;
                    while (q[i] - q_last[i] < -Math.PI) q[i] += 2 * Math.PI;
                }
            }

            // решение должно давать именно эту уставку
            var Mq = Fk(q);
            double dpos = Math.Sqrt(Sq(Mq[0, 3] - M[0, 3]) + Sq(Mq[1, 3] - M[1, 3]) + Sq(Mq[2, 3] - M[2, 3]));
            var Rq = new double[3, 3];
            var Rm = new double[3, 3];
            for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) { Rq[r, c] = Mq[r, c]; Rm[r, c] = M[r, c]; }
            double dang = Norm(LogR(Mul(Rm, T(Rq)))) * 180 / Math.PI;
            if (dpos > IkTolMm || dang > IkTolDeg)
            {
                err = "обратная кинематика не сходится с уставкой: " + Math.Round(dpos, 3) + " мм, " + Math.Round(dang, 3) + " град";
                return null;
            }

            // предельный шаг суставов
            if (q_last != null)
            {
                double max_step = Direct ? DirectMaxStepDeg * Math.PI / 180
                                         : MaxJointSpeedDeg * Math.PI / 180 * PeriodMs / 1000.0 * 1.5;
                for (int i = 0; i < 6; i++)
                {
                    double d = Math.Abs(q[i] - q_last[i]);
                    if (d > max_step)
                    {
                        err = "сустав " + (i + 1) + " должен повернуться на " + Math.Round(d * 180 / Math.PI, 2)
                            + " град за шаг (предел " + Math.Round(max_step * 180 / Math.PI, 2) + "): близко к особому положению или смена конфигурации";
                        return null;
                    }
                }
            }
            return q;
        }

        static string PoseMessage(double[] q_rad)
        {
            var ci = CultureInfo.InvariantCulture;
            var s = " pose ";
            for (int i = 0; i < 6; i++)
            {
                s += (q_rad[i] * 180 / Math.PI).ToString("0.####", ci);
                if (i < 5) s += ",";
            }
            return s + "\n";
        }

        // ---------- математика поворотов (3x3) ----------
        static double[,] Eye3() => new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        static double Sq(double x) => x * x;
        static double Norm(double[] a) => Math.Sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2]);
        static double Dist(double[] a, double[] b) => Math.Sqrt(Sq(a[0] - b[0]) + Sq(a[1] - b[1]) + Sq(a[2] - b[2]));
        static double[] Sub(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };

        static double[,] T(double[,] a)
        {
            var r = new double[3, 3];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) r[i, j] = a[j, i];
            return r;
        }

        static double[,] Mul(double[,] a, double[,] b)
        {
            var r = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    r[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j];
            return r;
        }

        /// <summary>вектор поворота (ось * угол, рад) матрицы поворота</summary>
        static double[] LogR(double[,] m)
        {
            double c = (m[0, 0] + m[1, 1] + m[2, 2] - 1) / 2;
            c = Math.Min(1, Math.Max(-1, c));
            double a = Math.Acos(c);
            if (a < 1e-12) return new double[3];
            if (a > Math.PI - 1e-6)
            {
                // около 180 градусов ось берётся из диагонали
                var ax = new double[3];
                for (int i = 0; i < 3; i++) ax[i] = Math.Sqrt(Math.Max((m[i, i] + 1) / 2, 0));
                int k = 0;
                if (ax[1] > ax[k]) k = 1;
                if (ax[2] > ax[k]) k = 2;
                var vv = new double[3];
                for (int j = 0; j < 3; j++) vv[j] = j == k ? ax[k] : (m[k, j] + m[j, k]) / (4 * ax[k]);
                double n = Norm(vv);
                return new[] { vv[0] / n * a, vv[1] / n * a, vv[2] / n * a };
            }
            double s = 2 * Math.Sin(a);
            return new[] { (m[2, 1] - m[1, 2]) / s * a, (m[0, 2] - m[2, 0]) / s * a, (m[1, 0] - m[0, 1]) / s * a };
        }

        /// <summary>матрица поворота по вектору поворота (формула Родрига)</summary>
        static double[,] ExpR(double[] wv)
        {
            double a = Norm(wv);
            if (a < 1e-15) return Eye3();
            double kx = wv[0] / a, ky = wv[1] / a, kz = wv[2] / a;
            double s = Math.Sin(a), c1 = 1 - Math.Cos(a);
            var K = new double[,] { { 0, -kz, ky }, { kz, 0, -kx }, { -ky, kx, 0 } };
            var K2 = Mul(K, K);
            var r = Eye3();
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) r[i, j] += s * K[i, j] + c1 * K2[i, j];
            return r;
        }

        /// <summary>убирает накопление ошибки округления (Грама-Шмидта по столбцам)</summary>
        static double[,] Orthonormalize(double[,] m)
        {
            var x = new[] { m[0, 0], m[1, 0], m[2, 0] };
            var y = new[] { m[0, 1], m[1, 1], m[2, 1] };
            double nx = Norm(x);
            for (int i = 0; i < 3; i++) x[i] /= nx;
            double d = x[0] * y[0] + x[1] * y[1] + x[2] * y[2];
            for (int i = 0; i < 3; i++) y[i] -= d * x[i];
            double ny = Norm(y);
            for (int i = 0; i < 3; i++) y[i] /= ny;
            var z = new[] { x[1] * y[2] - x[2] * y[1], x[2] * y[0] - x[0] * y[2], x[0] * y[1] - x[1] * y[0] };
            var r = new double[3, 3];
            for (int i = 0; i < 3; i++) { r[i, 0] = x[i]; r[i, 1] = y[i]; r[i, 2] = z[i]; }
            return r;
        }

        static void FromMatrix(Matrix<double> M, double[] pos, double[,] rot)
        {
            for (int i = 0; i < 3; i++)
            {
                pos[i] = M[i, 3];
                for (int j = 0; j < 3; j++) rot[i, j] = M[i, j];
            }
        }

        static Matrix<double> ToMatrix(double[] pos, double[,] rot)
        {
            var M = new Matrix<double>(4, 4);
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++) M[i, j] = rot[i, j];
                M[i, 3] = pos[i];
            }
            M[3, 3] = 1;
            return M;
        }
    }
}

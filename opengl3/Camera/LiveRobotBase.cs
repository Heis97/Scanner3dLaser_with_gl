using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace opengl3
{
    /// <summary>
    /// "Живая" база робота в системе камер по маркеру на фланце.
    ///
    /// Обозначения (как в HandEyeRefine):
    ///   marker_in_world - поза маркера на фланце в системе камер (приходит из NavigSysVision каждый кадр);
    ///   flange_in_base  - фланец в базе робота, прямая кинематика по углам суставов q;
    ///   flange_in_marker (X) - фланец в системе маркера, постоянна, пока маркер не переставляли на фланце
    ///                      (результат hand-eye [0], файл handeye_navig.txt).
    ///   marker_in_world = base_in_world * flange_in_base(q) * inv(X)
    ///   =>  base_in_world = marker_in_world * X * inv(flange_in_base(q))
    ///
    /// Раньше base_in_world считалась один раз при hand-eye и не менялась, поэтому любой сдвиг или вибрация стойки
    /// с камерами давали ошибку цели. Теперь она пересчитывается в каждом кадре по маркеру на фланце, а цели берутся
    /// из того же кадра: target_in_base = inv(base_in_world) * target_in_world. Сдвиг камер одинаково сдвигает и
    /// маркер фланца, и маркер пациента - и сокращается.
    ///
    /// Синхронизация по времени: кадр камер приходит с задержкой LatencyMs относительно момента съёмки, поэтому
    /// углы робота берутся на момент (приход кадра - LatencyMs) по истории поз робота (линейная интерполяция).
    /// Пока фланец движется быстрее MaxFlangeSpeedMmS, база не обновляется (держится последняя): ошибка
    /// синхронизации на большой скорости больше пользы от обновления.
    ///
    /// Защита от ошибок распознавания: если новая база отличается от текущей больше чем на MaxJumpMm / MaxJumpDeg,
    /// она принимается только после ConfirmFrames кадров подряд, согласных между собой (стойку действительно сдвинули).
    ///
    /// Класс не зависит от Emgu: матрицы 4x4 - double[4,4], прямая кинематика передаётся функцией (углы в градусах).
    /// </summary>
    public class LiveRobotBase
    {
        // ---------------- параметры ----------------
        /// <summary>включено ли обновление базы по маркеру на фланце</summary>
        public bool Enabled = true;
        /// <summary>задержка кадра камер относительно позы робота, мс (оценивается EstimateLatency)</summary>
        public double LatencyMs = 50;
        /// <summary>база обновляется, только если фланец движется медленнее, мм/с (поворот пересчитывается через плечо RotLeverMm)</summary>
        public double MaxFlangeSpeedMmS = 30;
        /// <summary>плечо для перевода угловой скорости фланца в линейную при проверке скорости, мм</summary>
        public double RotLeverMm = 150;
        /// <summary>
        /// изменение базы за кадр, которое принимается сразу (вибрация, медленный сдвиг стойки).
        /// Поворот стойки на 0.1 град сдвигает базу, удалённую от камер на 1.5 м, на ~2.6 мм - поэтому порог по мм не маленький.
        /// </summary>
        public double MaxJumpMm = 10, MaxJumpDeg = 1.0;
        /// <summary>большой скачок принимается только после стольких согласных кадров подряд</summary>
        public int ConfirmFrames = 5;
        /// <summary>допуск согласия кадров при подтверждении скачка</summary>
        public double ConfirmTolMm = 1.0, ConfirmTolDeg = 0.5;
        /// <summary>база считается свежей, если обновлялась не раньше чем столько мс назад (иначе цели в базе робота не выдаются)</summary>
        public double MaxAgeMs = 200;
        /// <summary>поза робота на момент кадра берётся, только если ближайшие записи истории не дальше, мс</summary>
        public double MaxQGapMs = 150;

        /// <summary>X: фланец в системе маркера (hand-eye [0]); null - живая база невозможна</summary>
        public double[,] FlangeInMarker;
        /// <summary>прямая кинематика: углы суставов в градусах -> фланец в базе 4x4 (та же, что в hand-eye)</summary>
        public Func<double[], double[,]> FkDeg;

        // ---------------- состояние ----------------
        /// <summary>принятая база робота в системе камер (null - ещё не определена)</summary>
        public double[,] Base { get { lock (lk) return base_ == null ? null : (double[,])base_.Clone(); } }
        /// <summary>отметка времени (Stopwatch) кадра, по которому принята база</summary>
        public long BaseTicks { get { lock (lk) return base_ticks; } }
        public string Status = "нет данных";
        public long Accepted, HeldMoving, HeldNoPose, Rejected, Relocated;

        readonly object lk = new object();
        double[,] base_;
        long base_ticks;
        double[,] cand;
        int cand_n;

        // история поз робота: время (Stopwatch) и углы, градусы
        const int HIST = 4096;
        readonly long[] h_t = new long[HIST];
        readonly double[][] h_q = new double[HIST][];
        int h_n, h_pos;

        public static double TicksToMs(long dt) => dt * 1000.0 / Stopwatch.Frequency;
        public static long MsToTicks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

        // ================= история поз робота =================
        /// <summary>добавить позу робота (углы в градусах) с отметкой времени Stopwatch.GetTimestamp() момента приёма</summary>
        public void AddRobotPose(long ticks, double[] q_deg)
        {
            if (q_deg == null || q_deg.Length < 6) return;
            lock (lk)
            {
                if (h_n > 0)
                {
                    int last = (h_pos - 1 + HIST) % HIST;
                    if (ticks <= h_t[last]) return;   // время должно расти
                }
                h_t[h_pos] = ticks;
                h_q[h_pos] = (double[])q_deg.Clone();
                h_pos = (h_pos + 1) % HIST;
                if (h_n < HIST) h_n++;
            }
        }

        /// <summary>
        /// углы робота на момент ticks: линейная интерполяция между соседними записями истории.
        /// false - нет записей рядом (ближайшая дальше MaxQGapMs) или момент позже последней записи больше чем на MaxQGapMs.
        /// </summary>
        public bool PoseAt(long ticks, out double[] q)
        {
            q = null;
            lock (lk)
            {
                if (h_n == 0) return false;
                int newest = (h_pos - 1 + HIST) % HIST;
                long gap = MsToTicks(MaxQGapMs);
                if (ticks >= h_t[newest])
                {
                    if (ticks - h_t[newest] > gap) return false;
                    q = (double[])h_q[newest].Clone();   // робот не присылал новую позу - считаем, что стоит
                    return true;
                }
                // ищем пару записей a <= ticks < b, идя от новых к старым
                for (int k = 1; k < h_n; k++)
                {
                    int b = (h_pos - k + HIST) % HIST;
                    int a = (h_pos - k - 1 + HIST) % HIST;
                    if (h_t[a] <= ticks && ticks < h_t[b])
                    {
                        if (h_t[b] - h_t[a] > 2 * gap) return false;   // дыра в истории
                        double f = (double)(ticks - h_t[a]) / (h_t[b] - h_t[a]);
                        q = new double[6];
                        for (int i = 0; i < 6; i++) q[i] = h_q[a][i] + (h_q[b][i] - h_q[a][i]) * f;
                        return true;
                    }
                }
                return false;   // момент раньше всей истории
            }
        }

        /// <summary>сколько поз робота пришло за последнюю секунду (для контроля потока углов от робота)</summary>
        public int PoseRateHz(long now_ticks)
        {
            lock (lk)
            {
                int n = 0;
                long from = now_ticks - Stopwatch.Frequency;
                for (int k = 1; k <= h_n; k++)
                {
                    int i = (h_pos - k + HIST) % HIST;
                    if (h_t[i] < from) break;
                    n++;
                }
                return n;
            }
        }

        /// <summary>робот неподвижен последние window_ms (все суставы изменились меньше tol_deg)</summary>
        public bool RobotStill(long now_ticks, double window_ms = 300, double tol_deg = 0.01)
        {
            double[] q0, q1;
            if (!PoseAt(now_ticks, out q1)) return false;
            if (!PoseAt(now_ticks - MsToTicks(window_ms), out q0)) return false;
            for (int i = 0; i < 6; i++) if (Math.Abs(q1[i] - q0[i]) > tol_deg) return false;
            // и между ними тоже (а не туда-обратно)
            if (!PoseAt(now_ticks - MsToTicks(window_ms / 2), out var qm)) return false;
            for (int i = 0; i < 6; i++) if (Math.Abs(qm[i] - q0[i]) > tol_deg) return false;
            return true;
        }

        // ================= обновление базы =================
        /// <summary>
        /// Новый кадр: поза маркера на фланце в системе камер и отметка времени прихода кадра (Stopwatch).
        /// true - база обновлена по этому кадру.
        /// </summary>
        public bool Update(double[,] marker_in_world, long frame_ticks)
        {
            if (!Enabled) { Status = "выключено"; return false; }
            if (FlangeInMarker == null || FkDeg == null) { Status = "нет калибровки фланец-маркер (hand-eye)"; return false; }
            if (marker_in_world == null) { Status = "маркер на фланце не виден"; return false; }

            long t = frame_ticks - MsToTicks(LatencyMs);
            if (!PoseAt(t, out var q))
            {
                HeldNoPose++;
                Status = "нет позы робота на момент кадра (робот не присылает углы?)";
                return false;
            }
            var F = FkDeg(q);
            if (F == null) { HeldNoPose++; Status = "ошибка прямой кинематики"; return false; }

            // скорость фланца на момент кадра
            if (PoseAt(t - MsToTicks(40), out var q_prev))
            {
                var Fp = FkDeg(q_prev);
                if (Fp != null)
                {
                    double v = (DistMm(F, Fp) + AngRad(F, Fp) * RotLeverMm) / 0.040;
                    if (v > MaxFlangeSpeedMmS)
                    {
                        HeldMoving++;
                        Status = "робот движется (" + Math.Round(v) + " мм/с) - база удержана";
                        return false;
                    }
                }
            }

            var B = Mul(Mul(marker_in_world, FlangeInMarker), InvRigid(F));

            lock (lk)
            {
                if (base_ != null && DistMm(B, base_) <= MaxJumpMm && AngRad(B, base_) * 180 / Math.PI <= MaxJumpDeg)
                {
                    Accept(B, frame_ticks);
                    Status = "обновлена";
                    return true;
                }
                // первый кадр или скачок: нужны ConfirmFrames согласных кадров подряд
                if (cand != null && DistMm(B, cand) <= ConfirmTolMm && AngRad(B, cand) * 180 / Math.PI <= ConfirmTolDeg) cand_n++;
                else { cand = B; cand_n = 1; }
                if (cand_n >= ConfirmFrames)
                {
                    bool first = base_ == null;
                    double d = first ? 0 : DistMm(B, base_);
                    Accept(B, frame_ticks);
                    if (!first) Relocated++;
                    Status = first ? "определена" : "система навигации сдвинута на " + Math.Round(d, 1) + " мм - база обновлена";
                    return true;
                }
                Rejected++;
                Status = (base_ == null ? "определение базы: " : "скачок базы, подтверждение: ") + cand_n + "/" + ConfirmFrames;
                return false;
            }
        }

        void Accept(double[,] B, long ticks)
        {
            base_ = B;
            base_ticks = ticks;
            cand = null;
            cand_n = 0;
            Accepted++;
        }

        /// <summary>база есть и обновлялась не раньше MaxAgeMs назад</summary>
        public bool IsFresh(long now_ticks)
        {
            lock (lk) return base_ != null && TicksToMs(now_ticks - base_ticks) <= MaxAgeMs;
        }

        /// <summary>сбросить базу (например, после новой калибровки hand-eye)</summary>
        public void Reset()
        {
            lock (lk) { base_ = null; cand = null; cand_n = 0; }
            Status = "сброшено";
        }

        // ================= оценка задержки =================
        readonly List<long> rec_t = new List<long>();
        readonly List<double[,]> rec_m = new List<double[,]>();
        long rec_until;
        /// <summary>идёт запись кадров для оценки задержки</summary>
        public bool Recording { get { lock (lk) return rec_until > 0; } }

        /// <summary>начать запись кадров маркера на фланце на seconds секунд (робот должен равномерно двигаться)</summary>
        public void StartLatencyRecord(double seconds)
        {
            lock (lk)
            {
                rec_t.Clear(); rec_m.Clear();
                rec_until = Stopwatch.GetTimestamp() + MsToTicks(seconds * 1000);
            }
        }

        /// <summary>добавить кадр в запись (вызывать каждый кадр, независимо от Update); true - запись только что закончилась</summary>
        public bool RecordFrame(double[,] marker_in_world, long frame_ticks)
        {
            lock (lk)
            {
                if (rec_until == 0) return false;
                if (marker_in_world != null) { rec_t.Add(frame_ticks); rec_m.Add((double[,])marker_in_world.Clone()); }
                if (frame_ticks < rec_until) return false;
                rec_until = 0;
                return true;
            }
        }

        /// <summary>
        /// Оценка задержки по записи: для каждой задержки L из диапазона по всем кадрам считается база,
        /// при верной L база постоянна (стойка с камерами не двигалась), при неверной - "гуляет" вместе с движением робота.
        /// Выбирается L с наименьшим разбросом. Возвращает лучшую L (мс) или NaN; report - таблица.
        /// </summary>
        public double EstimateLatency(double from_ms, double to_ms, double step_ms, out string report)
        {
            var sb = new StringBuilder();
            List<long> ts; List<double[,]> ms;
            lock (lk) { ts = new List<long>(rec_t); ms = new List<double[,]>(rec_m); }
            report = "";
            if (FlangeInMarker == null || FkDeg == null) { report = "нет калибровки фланец-маркер"; return double.NaN; }
            if (ts.Count < 10) { report = "мало кадров в записи (" + ts.Count + ")"; return double.NaN; }

            // размах движения фланца за запись: если робот почти стоял, задержку не определить
            double best_L = double.NaN, best_s = double.MaxValue;
            for (double L = from_ms; L <= to_ms + 1e-9; L += step_ms)
            {
                var ps = new List<double[,]>();
                for (int i = 0; i < ts.Count; i++)
                {
                    if (!PoseAt(ts[i] - MsToTicks(L), out var q)) continue;
                    var F = FkDeg(q);
                    if (F == null) continue;
                    ps.Add(Mul(Mul(ms[i], FlangeInMarker), InvRigid(F)));
                }
                if (ps.Count < 10) continue;
                // разброс базы: СКО начала координат + СКО поворота (через плечо RotLeverMm)
                double mx = 0, my = 0, mz = 0;
                foreach (var B in ps) { mx += B[0, 3]; my += B[1, 3]; mz += B[2, 3]; }
                mx /= ps.Count; my /= ps.Count; mz /= ps.Count;
                double sp = 0, sr = 0;
                var B0 = ps[ps.Count / 2];
                foreach (var B in ps)
                {
                    sp += Sq(B[0, 3] - mx) + Sq(B[1, 3] - my) + Sq(B[2, 3] - mz);
                    sr += Sq(AngRad(B, B0) * RotLeverMm);
                }
                double s = Math.Sqrt((sp + sr) / ps.Count);
                sb.AppendLine("задержка " + L.ToString("0") + " мс: разброс базы " + s.ToString("0.000") + " мм (кадров " + ps.Count + ")");
                if (s < best_s) { best_s = s; best_L = L; }
            }
            if (!double.IsNaN(best_L)) sb.AppendLine("лучшая задержка: " + best_L.ToString("0") + " мс, разброс " + best_s.ToString("0.000") + " мм");
            report = sb.ToString();
            return best_L;
        }

        // ================= матрицы 4x4 =================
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

        /// <summary>обратная к жёсткому преобразованию [R t; 0 1]: [R^T -R^T t; 0 1]</summary>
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

        public static double DistMm(double[,] a, double[,] b)
        {
            return Math.Sqrt(Sq(a[0, 3] - b[0, 3]) + Sq(a[1, 3] - b[1, 3]) + Sq(a[2, 3] - b[2, 3]));
        }

        /// <summary>угол поворота между ориентациями a и b, рад</summary>
        public static double AngRad(double[,] a, double[,] b)
        {
            double tr = 0;   // след a_R^T * b_R
            for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) tr += a[r, c] * b[r, c];
            double c1 = (tr - 1) / 2;
            if (c1 > 1) c1 = 1;
            if (c1 < -1) c1 = -1;
            return Math.Acos(c1);
        }

        static double Sq(double x) => x * x;

        // ================= самопроверка на синтетических данных =================
        /// <summary>
        /// Проверка без робота и камер: синтетический робот (простая кинематика), синтетический маркер на фланце,
        /// стойка с камерами сдвигается, робот движется, кадры приходят с задержкой, бывают ошибочные кадры.
        /// Возвращает текст отчёта; ok = false, если какая-то проверка не прошла.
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

            var rnd = new Random(1);
            Func<double[], double[,]> fk = SynthFk;
            var X = Pose(55, 55, -30, 20, -10, 90);           // фланец в системе маркера
            var B0 = Pose(-400, 150, 1500, 170, 5, -30);      // база робота в системе камер
            double[] q0 = { 10, -60, 80, -20, 70, 15 };
            long f = Stopwatch.Frequency;
            long t0 = 1000 * f;                                 // условное время, тики

            Func<double[,], double[], double[,]> MarkerAt = (B, q) => Mul(Mul(B, fk(q)), InvRigid(X));

            // 1. робот стоит, стойка неподвижна: база восстанавливается точно
            var lb = new LiveRobotBase { FlangeInMarker = X, FkDeg = fk, LatencyMs = 40 };
            for (int k = 0; k <= 200; k++) lb.AddRobotPose(t0 + k * f / 100, q0);   // 100 Гц, 2 с
            long tf = t0 + f;                                    // кадр на 1-й секунде
            bool upd = false;
            for (int k = 0; k < lb.ConfirmFrames; k++) upd = lb.Update(MarkerAt(B0, q0), tf + k * f / 60);
            Check("1. база по неподвижному роботу", upd && DistMm(lb.Base, B0) < 1e-6 && AngRad(lb.Base, B0) < 1e-9,
                  "ошибка " + DistMm(lb.Base ?? B0, B0).ToString("0.000000") + " мм");

            // 2. цель в базе не меняется при сдвиге стойки (маркер фланца и маркер пациента сдвигаются вместе)
            var T_in_base = Pose(300, -100, 200, 0, 30, 0);
            var T_world0 = Mul(B0, T_in_base);
            var t_before = Mul(InvRigid(lb.Base), T_world0);
            var B1 = Mul(Pose(0.3, -0.2, 0.2, 0.05, -0.03, 0.06), B0);   // вибрация стойки: 0.3 мм и 0.05 град у камер
            long tf1 = tf + f / 10;
            upd = lb.Update(MarkerAt(B1, q0), tf1);
            var T_world1 = Mul(B1, T_in_base);
            var t_after = Mul(InvRigid(lb.Base), T_world1);
            Check("2. небольшой сдвиг стойки принят сразу, цель в базе та же", upd && DistMm(t_after, t_before) < 1e-6,
                  "изменение цели " + DistMm(t_after, t_before).ToString("0.000000") + " мм");
            // без живой базы (старая постоянная база B0) цель уехала бы:
            var t_old = Mul(InvRigid(B0), T_world1);
            sb.AppendLine("      (с постоянной базой ошибка цели была бы " + DistMm(t_old, T_in_base).ToString("0.00") + " мм)");

            // 3. стойку переставили на 300 мм: подтверждение ConfirmFrames кадров, потом принято
            var B2 = Mul(Pose(300, 50, -100, 0, 0, 25), B0);
            int accepted_at = -1;
            for (int k = 0; k < lb.ConfirmFrames + 2; k++)
            {
                if (lb.Update(MarkerAt(B2, q0), tf1 + (k + 1) * f / 60) && accepted_at < 0) accepted_at = k + 1;
            }
            Check("3. перестановка стойки принята после подтверждения", accepted_at == lb.ConfirmFrames && DistMm(lb.Base, B2) < 1e-6,
                  "принято на кадре " + accepted_at + " из " + lb.ConfirmFrames);

            // 4. одиночный ошибочный кадр (не тот маркер, скачок 30 мм) отбрасывается
            var bad = Mul(Pose(30, 0, 0, 0, 0, 0), MarkerAt(B2, q0));
            long tf4 = tf1 + 20 * f / 60;
            bool upd_bad = lb.Update(bad, tf4);
            bool upd_good = lb.Update(MarkerAt(B2, q0), tf4 + f / 60);
            Check("4. одиночный ошибочный кадр отброшен", !upd_bad && upd_good && DistMm(lb.Base, B2) < 1e-6, null);

            // 5. робот медленно движется, кадр запаздывает на 45 мс
            double Ltrue = 45;
            double[] qv = { 1.5, 1.2, -1.0, 1.5, 1.2, 1.8 };   // град/с
            Func<double, double[]> QAt = tsec => { var q = new double[6]; for (int i = 0; i < 6; i++) q[i] = q0[i] + qv[i] * tsec; return q; };
            var lb5 = new LiveRobotBase { FlangeInMarker = X, FkDeg = fk, LatencyMs = Ltrue, MaxFlangeSpeedMmS = 1000, MaxJumpMm = 50, MaxJumpDeg = 10 };
            var lb5z = new LiveRobotBase { FlangeInMarker = X, FkDeg = fk, LatencyMs = 0, MaxFlangeSpeedMmS = 1000, MaxJumpMm = 50, MaxJumpDeg = 10 };
            for (int k = 0; k <= 600; k++) { var q = QAt(k / 100.0); lb5.AddRobotPose(t0 + k * f / 100, q); lb5z.AddRobotPose(t0 + k * f / 100, q); }
            double e_ok = 0, e_zero = 0, vflange = 0;
            for (int k = 0; k < 200; k++)
            {
                double ts = 1.0 + k / 60.0;                       // момент съёмки, с
                var m = MarkerAt(B0, QAt(ts));
                long arrive = t0 + (long)((ts + Ltrue / 1000) * f);
                lb5.Update(m, arrive);
                lb5z.Update(m, arrive);
                if (k > 10)
                {
                    e_ok = Math.Max(e_ok, DistMm(lb5.Base, B0));
                    e_zero = Math.Max(e_zero, DistMm(lb5z.Base, B0));
                }
            }
            vflange = DistMm(fk(QAt(1)), fk(QAt(2)));
            Check("5. движение робота с задержкой кадра 45 мс: учёт задержки", e_ok < 0.05,
                  "ошибка базы " + e_ok.ToString("0.000") + " мм; без учёта задержки " + e_zero.ToString("0.000") + " мм; скорость фланца ~" + vflange.ToString("0") + " мм/с");

            // 6. быстрое движение: база удерживается
            var lb6 = new LiveRobotBase { FlangeInMarker = X, FkDeg = fk, LatencyMs = 40, MaxFlangeSpeedMmS = 30 };
            for (int k = 0; k <= 300; k++) lb6.AddRobotPose(t0 + k * f / 100, k < 150 ? q0 : new[] { q0[0] + (k - 150) * 0.2, q0[1], q0[2], q0[3], q0[4], q0[5] });
            for (int k = 0; k < lb6.ConfirmFrames; k++) lb6.Update(MarkerAt(B0, q0), t0 + f + k * f / 60);
            long tm = t0 + (long)(2.5 * f);
            var qm = new[] { q0[0] + (2.5 - 0.04 - 1.5) * 100 * 0.2, q0[1], q0[2], q0[3], q0[4], q0[5] };
            bool upd6 = lb6.Update(MarkerAt(B0, qm), tm);
            Check("6. быстрое движение (20 град/с по 1-му суставу): база удержана", !upd6 && lb6.HeldMoving > 0, lb6.Status);

            // 7. оценка задержки по записи
            var lb7 = new LiveRobotBase { FlangeInMarker = X, FkDeg = fk, LatencyMs = 0 };
            for (int k = 0; k <= 600; k++) lb7.AddRobotPose(t0 + k * f / 100, QAt(k / 100.0));
            lb7.rec_until = long.MaxValue;
            for (int k = 0; k < 180; k++)
            {
                double ts = 1.0 + k / 60.0;
                var m = MarkerAt(B0, QAt(ts));
                // шум измерения маркера ~0.05 мм
                m[0, 3] += (rnd.NextDouble() - 0.5) * 0.1; m[1, 3] += (rnd.NextDouble() - 0.5) * 0.1; m[2, 3] += (rnd.NextDouble() - 0.5) * 0.1;
                lb7.rec_t.Add(t0 + (long)((ts + Ltrue / 1000) * f)); lb7.rec_m.Add(m);
            }
            double Lest = lb7.EstimateLatency(0, 120, 5, out var rep);
            Check("7. оценка задержки по записи", Math.Abs(Lest - Ltrue) <= 5, "оценка " + Lest + " мс, истинная " + Ltrue + " мс");

            ok = all;
            sb.AppendLine(all ? "ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ" : "ЕСТЬ ОШИБКИ");
            return sb.ToString();
        }

        /// <summary>поза из x, y, z (мм) и поворотов вокруг X, Y, Z (градусы): Rz * Ry * Rx</summary>
        public static double[,] Pose(double x, double y, double z, double ax, double ay, double az)
        {
            var m = Mul(Mul(Rot(2, az), Rot(1, ay)), Rot(0, ax));
            m[0, 3] = x; m[1, 3] = y; m[2, 3] = z;
            return m;
        }

        static double[,] Rot(int axis, double deg)
        {
            double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            var m = new double[4, 4];
            m[0, 0] = m[1, 1] = m[2, 2] = m[3, 3] = 1;
            int i = (axis + 1) % 3, j = (axis + 2) % 3;
            m[i, i] = c; m[i, j] = -s;
            m[j, i] = s; m[j, j] = c;
            return m;
        }

        /// <summary>условная 6-осевая кинематика для самопроверки (не RC5)</summary>
        static double[,] SynthFk(double[] q)
        {
            var m = Rot(2, q[0]);
            m = Mul(m, Pose(0, 0, 300, 0, 0, 0));
            m = Mul(m, Rot(1, q[1]));
            m = Mul(m, Pose(0, 0, 400, 0, 0, 0));
            m = Mul(m, Rot(1, q[2]));
            m = Mul(m, Pose(350, 0, 0, 0, 0, 0));
            m = Mul(m, Rot(0, q[3]));
            m = Mul(m, Rot(1, q[4]));
            m = Mul(m, Rot(0, q[5]));
            m = Mul(m, Pose(100, 0, 0, 0, 0, 0));
            return m;
        }
    }
}

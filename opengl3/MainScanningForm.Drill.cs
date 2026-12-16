using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using WF = System.Windows.Forms;

namespace opengl3
{
    /// <summary>
    /// Вкладка "Сверлильный узел" в навигации: подключение узла, усилие (граммы, график, вектор в 3D), тарировка и калибровка,
    /// ручное управление, настройки и сверление на цели после ввода инструмента по оси (вкладка "Выполнение целевых позиций", шаг 2).
    ///
    /// Инструмент во фланце (поле на вкладке выполнения) = кончик сверла при подаче в нуле (после хоминга).
    /// Подача двигает сверло вдоль оси Z инструмента, поэтому кончик относительно точки входа = смещение робота по оси + положение подачи.
    /// Два тензодатчика стоят параллельно на оси: усилие на оси = сумма каналов.
    /// </summary>
    public partial class MainScanningForm
    {
        DrillUnit drill_unit;
        DrillSettings drill_cfg;
        WF.TabPage tabPage_drill_unit;
        WF.ComboBox drill_cb_port, drill_cb_cal_mode, drill_cb_adc_rate;
        WF.Label drill_lab_status, drill_lab_conn;
        WF.TextBox drill_tb_log;
        DrillForcePanel drill_force_panel;
        WF.NumericUpDown drill_num_jog_v, drill_num_move_mm, drill_num_spin, drill_num_cal_g, drill_num_tau, drill_num_arrow;
        WF.NumericUpDown drill_num_depth, drill_num_feed, drill_num_pwm;
        WF.NumericUpDown drill_num_spm, drill_num_vmax, drill_num_acc, drill_num_travel, drill_num_homev, drill_num_backoff;
        WF.NumericUpDown drill_num_fmax, drill_num_btdrop, drill_num_btmin, drill_num_dwell, drill_num_spinms, drill_num_wd;
        WF.CheckBox drill_chk_endinv, drill_chk_dirinv, drill_chk_log, drill_chk_autotare, drill_chk_arrow;
        WF.Timer drill_ui_timer;

        /// <summary>сверление запущено кнопкой "на цели": следим, чтобы робот оставался на оси</summary>
        bool drill_on_target;
        double drill_peak_f;
        double drill_tip_start;                 // кончик относительно точки входа в момент запуска (на цели)
        DateTime drill_last_push = DateTime.MinValue;
        readonly List<double[]> drill_cal_samples = new List<double[]>();
        DateTime drill_cal_until = DateTime.MinValue;
        /// <summary>действие после авто-тарировки (запуск сверления) и срок ожидания</summary>
        Action drill_after_tare;
        DateTime drill_tare_deadline;

        void drill_build_ui()
        {
            if (tabPage_drill_unit != null || tabControl_navig_process_tab == null) return;
            drill_cfg = DrillSettings.Load();

            var tab = new WF.TabPage { Text = "Сверлильный узел", AutoScroll = true, UseVisualStyleBackColor = true };
            tabPage_drill_unit = tab;
            tabControl_navig_process_tab.Controls.Add(tab);

            WF.Label L(string text, int lx, int ly, int w = 200)
            {
                var l = new WF.Label { Text = text, Location = new Point(lx, ly + 3), Size = new Size(w, 20) };
                tab.Controls.Add(l); return l;
            }
            WF.NumericUpDown N(int nx, int ny, double val, double min, double max, int dec = 0, double inc = 1)
            {
                var n = new WF.NumericUpDown
                {
                    Location = new Point(nx, ny),
                    Size = new Size(90, 22),
                    Minimum = (decimal)min,
                    Maximum = (decimal)max,
                    DecimalPlaces = dec,
                    Increment = (decimal)inc
                };
                n.Value = (decimal)Math.Max(min, Math.Min(max, val));
                tab.Controls.Add(n); return n;
            }
            WF.Button B(string text, int bx, int by, int w, EventHandler h, int hgt = 30)
            {
                var b = new WF.Button { Text = text, Location = new Point(bx, by), Size = new Size(w, hgt) };
                b.Click += h; tab.Controls.Add(b); return b;
            }
            WF.CheckBox C(string text, int cx, int cy, int w, bool val)
            {
                var c = new WF.CheckBox { Text = text, Location = new Point(cx, cy + 2), Size = new Size(w, 22), Checked = val };
                tab.Controls.Add(c); return c;
            }

            int x = 10, y = 10;
            // ---- подключение ----
            L("Порт", x, y, 40);
            drill_cb_port = new WF.ComboBox { Location = new Point(x + 45, y), Size = new Size(100, 22), DropDownStyle = WF.ComboBoxStyle.DropDownList };
            tab.Controls.Add(drill_cb_port);
            drill_fill_ports();
            B("Обновить", x + 155, y - 2, 90, (s, e) => drill_fill_ports());
            B("Подключить", x + 255, y - 2, 110, (s, e) => drill_connect());
            B("Отключить", x + 375, y - 2, 100, (s, e) => drill_disconnect());
            drill_lab_conn = L("не подключён", x + 490, y, 370);
            y += 36;

            drill_lab_status = new WF.Label { Location = new Point(x, y), Size = new Size(860, 96), Font = new Font("Consolas", 9F), BorderStyle = WF.BorderStyle.FixedSingle };
            tab.Controls.Add(drill_lab_status);
            y += 102;

            // ---- усилие: число, вектор, график ----
            drill_force_panel = new DrillForcePanel { Location = new Point(x, y), Size = new Size(860, 150) };
            tab.Controls.Add(drill_force_panel);
            y += 158;
            var btare = B("Тарировать (ноль)", x, y - 2, 160, (s, e) => { if (drill_check()) drill_unit.Tare(); });
            btare.Font = new Font(btare.Font, FontStyle.Bold);
            L("Сглаживание экрана, с", x + 175, y, 150);
            drill_num_tau = N(x + 325, y, drill_cfg.DisplayTauS, 0, 5, 2, 0.1);
            drill_num_tau.ValueChanged += (s, e) => { drill_cfg.DisplayTauS = (double)drill_num_tau.Value; if (drill_unit != null) drill_unit.DisplayTauS = drill_cfg.DisplayTauS; };
            drill_chk_arrow = C("Вектор усилия в 3D, мм на 100 г:", x + 430, y, 240, drill_cfg.ShowArrow3d);
            drill_num_arrow = N(x + 670, y, drill_cfg.ArrowMmPer100g, 0.1, 1000, 1, 1);
            y += 32;
            L("Калибровка: груз, г", x, y, 130);
            drill_num_cal_g = N(x + 130, y, 500, 1, 100000, 0, 10);
            drill_cb_cal_mode = new WF.ComboBox { Location = new Point(x + 230, y), Size = new Size(250, 22), DropDownStyle = WF.ComboBoxStyle.DropDownList };
            drill_cb_cal_mode.Items.AddRange(new object[] { "Ось: оба датчика (сумма)", "Только канал 1 (AIN0-AIN1)", "Только канал 2 (AIN2-AIN3)" });
            drill_cb_cal_mode.SelectedIndex = 0;
            tab.Controls.Add(drill_cb_cal_mode);
            B("Калибровать по грузу", x + 490, y - 2, 170, (s, e) => drill_cal_start());
            y += 28;
            L("Без нагрузки - \"Тарировать\". Затем груз по оси сверла в направлении сверления (давит на кончик) - \"Калибровать\": 1 с усреднения, коэффициенты обоих датчиков и полярность подбираются сами.", x, y, 860).Height = 34;
            y += 42;

            // ---- аварийные и основные ----
            var bstop = B("СТОП", x, y, 140, (s, e) => { drill_after_tare = null; drill_unit?.Stop(); drill_on_target = false; }, 50);
            bstop.BackColor = Color.FromArgb(220, 60, 60); bstop.ForeColor = Color.White; bstop.Font = new Font(bstop.Font.FontFamily, 12F, FontStyle.Bold);
            B("Прервать (отвод)", x + 150, y, 150, (s, e) => { drill_after_tare = null; drill_unit?.Abort(); }, 50);
            B("Хоминг (концевик)", x + 310, y, 150, (s, e) => { if (drill_check()) drill_unit.Home(); }, 50);
            B("Ноль здесь (без концевика)", x + 470, y, 190, (s, e) => { if (drill_check()) drill_unit.Zero(); }, 50);
            B("Мотор подачи вкл", x + 670, y, 190, (s, e) => { if (drill_check()) drill_unit.Motor(true); }, 24);
            B("Отпустить вал (сброс нуля)", x + 670, y + 26, 190, (s, e) => { if (drill_check()) drill_unit.Motor(false); }, 24);
            y += 60;

            // ---- ручное перемещение ----
            L("Ручная подача, мм/с", x, y, 140);
            drill_num_jog_v = N(x + 145, y, 2, 0.1, 50, 1, 0.5);
            var bjb = B("◀ Отвод (держать)", x + 245, y - 2, 150, (s, e) => { });
            var bjf = B("Подача ▶ (держать)", x + 405, y - 2, 150, (s, e) => { });
            bjb.MouseDown += (s, e) => { if (drill_check()) drill_unit.Jog(-(double)drill_num_jog_v.Value); };
            bjf.MouseDown += (s, e) => { if (drill_check()) drill_unit.Jog((double)drill_num_jog_v.Value); };
            bjb.MouseUp += (s, e) => drill_unit?.Jog(0);
            bjf.MouseUp += (s, e) => drill_unit?.Jog(0);
            bjb.MouseLeave += (s, e) => { if (WF.Control.MouseButtons != WF.MouseButtons.None) drill_unit?.Jog(0); };
            bjf.MouseLeave += (s, e) => { if (WF.Control.MouseButtons != WF.MouseButtons.None) drill_unit?.Jog(0); };
            y += 32;
            L("Положение подачи, мм", x, y, 140);
            drill_num_move_mm = N(x + 145, y, 0, 0, 1000, 2, 0.5);
            B("Ехать", x + 245, y - 2, 90, (s, e) => { if (drill_check()) drill_unit.Move((double)drill_num_move_mm.Value); });
            y += 32;
            L("Шпиндель, ШИМ (-255..255)", x, y, 170);
            drill_num_spin = N(x + 175, y, drill_cfg.Pwm, -255, 255);
            B("Шпиндель вкл", x + 275, y - 2, 120, (s, e) => { if (drill_check()) drill_unit.Spin((int)drill_num_spin.Value); });
            B("Шпиндель выкл", x + 405, y - 2, 120, (s, e) => drill_unit?.Spin(0));
            y += 40;

            // ---- сверление ----
            L("Глубина от точки входа, мм", x, y, 180);
            drill_num_depth = N(x + 185, y, drill_cfg.DepthMm, 0.1, 500, 2, 0.5);
            L("Подача, мм/с", x + 290, y, 90);
            drill_num_feed = N(x + 380, y, drill_cfg.FeedMmS, 0.01, 50, 2, 0.1);
            L("ШИМ шпинделя", x + 485, y, 100);
            drill_num_pwm = N(x + 585, y, drill_cfg.Pwm, -255, 255);
            y += 32;
            B("3. Сверлить на цели (после шага 2 на вкладке выполнения)", x, y, 420, (s, e) => drill_on_target_start(false), 40);
            B("Сверлить на глубину от текущего положения (без навигации)", x + 430, y, 430, (s, e) => drill_manual_start(false), 40);
            y += 48;
            drill_chk_autotare = C("Тарировать перед сверлением (сверло не касается)", x, y, 380, drill_cfg.AutoTare);
            drill_chk_log = C("Писать телеметрию сверления в CSV (папка drill_logs)", x + 400, y, 460, true);
            y += 32;

            // ---- настройки ----
            L("Настройки узла (отправляются при подключении, перед сверлением и кнопкой ниже):", x, y, 700);
            y += 26;
            int c2 = x + 290, c3 = x + 580;
            L("Шагов на мм подачи", x, y); drill_num_spm = N(x + 190, y, drill_cfg.StepsPerMm, 1, 100000, 2, 10);
            L("Макс. скорость, мм/с", c2, y); drill_num_vmax = N(c2 + 190, y, drill_cfg.VMax, 0.1, 100, 1, 0.5);
            L("Ускорение, мм/с²", c3, y, 180); drill_num_acc = N(c3 + 180, y, drill_cfg.Accel, 1, 2000, 0, 5);
            y += 28;
            L("Рабочий ход, мм", x, y); drill_num_travel = N(x + 190, y, drill_cfg.Travel, 1, 1000, 1, 1);
            L("Скорость хоминга, мм/с", c2, y); drill_num_homev = N(c2 + 190, y, drill_cfg.HomeV, 0.1, 50, 1, 0.5);
            L("Отскок от концевика, мм", c3, y, 180); drill_num_backoff = N(c3 + 180, y, drill_cfg.Backoff, 0, 20, 2, 0.5);
            y += 28;
            drill_chk_endinv = C("Концевик сработал = LOW", x, y, 270, drill_cfg.EndInv);
            drill_chk_dirinv = C("Инверсия направления подачи", c2, y, 280, drill_cfg.DirInv);
            L("АЦП, выборок/с", c3, y, 120);
            drill_cb_adc_rate = new WF.ComboBox { Location = new Point(c3 + 120, y), Size = new Size(80, 22), DropDownStyle = WF.ComboBoxStyle.DropDownList };
            drill_cb_adc_rate.Items.AddRange(new object[] { "20", "45", "90", "175", "330", "600", "1000" });
            drill_cb_adc_rate.SelectedIndex = Math.Max(0, Math.Min(6, drill_cfg.AdcRate));
            tab.Controls.Add(drill_cb_adc_rate);
            y += 28;
            L("Предел усилия, г (0 - выкл)", x, y); drill_num_fmax = N(x + 190, y, drill_cfg.FMaxG, 0, 1000000, 0, 10);
            L("Провал: падение от пика, %", c2, y); drill_num_btdrop = N(c2 + 190, y, drill_cfg.BtDropPct, 0, 99, 0, 5);
            L("Провал: мин. пик, г", c3, y, 180); drill_num_btmin = N(c3 + 180, y, drill_cfg.BtMinG, 0, 1000000, 0, 10);
            y += 28;
            L("Выдержка на глубине, мс", x, y); drill_num_dwell = N(x + 190, y, drill_cfg.DwellMs, 0, 60000, 0, 50);
            L("Разгон шпинделя, мс", c2, y); drill_num_spinms = N(c2 + 190, y, drill_cfg.SpinMs, 0, 10000, 0, 50);
            L("Сторож связи, мс", c3, y, 180); drill_num_wd = N(c3 + 180, y, drill_cfg.WatchdogMs, 0, 10000, 0, 50);
            y += 32;
            B("Применить и сохранить настройки", x, y, 260, (s, e) => { drill_read_cfg(); drill_cfg.Save(); drill_send_cfg(); });
            B("Прочитать настройки из узла", x + 270, y, 220, (s, e) => drill_unit?.Send("GET"));
            y += 40;

            drill_tb_log = new WF.TextBox { Location = new Point(x, y), Size = new Size(860, 150), Multiline = true, ReadOnly = true, ScrollBars = WF.ScrollBars.Vertical, Font = new Font("Consolas", 8.5F) };
            tab.Controls.Add(drill_tb_log);

            drill_ui_timer = new WF.Timer { Interval = 50 };
            drill_ui_timer.Tick += (s, e) => drill_ui_tick();
            drill_ui_timer.Start();
            FormClosing += (s, e) => { drill_cfg_from_ui_quiet(); drill_unit?.Disconnect(); drill_unit?.StopLog(); };
        }

        // ---------------- подключение ----------------
        void drill_fill_ports()
        {
            drill_cb_port.Items.Clear();
            var ports = System.IO.Ports.SerialPort.GetPortNames().OrderBy(p => p).ToArray();
            drill_cb_port.Items.AddRange(ports);
            if (ports.Length == 0) return;
            int k = Array.IndexOf(ports, drill_cfg.Port);
            drill_cb_port.SelectedIndex = k >= 0 ? k : ports.Length - 1;
        }

        void drill_connect()
        {
            var port = drill_cb_port.SelectedItem as string;
            if (string.IsNullOrEmpty(port)) { drill_log("Порт не выбран"); return; }
            drill_disconnect();
            var d = new DrillUnit { DisplayTauS = drill_cfg.DisplayTauS };
            d.EventReceived += ev => drill_on_event(ev);
            d.LineReceived += line => drill_on_line(line);
            d.Ready += () => drill_send_cfg_async();
            if (!d.Connect(port)) { drill_log("Не удалось открыть " + port); return; }
            drill_unit = d;
            drill_cfg.Port = port;
            drill_cfg.Save();
            drill_lab_conn.Text = port + ": ждём прошивку...";
            drill_log("Открыт " + port + ", " + DrillUnit.Baud + " бод. Ардуино перезагружается при открытии порта (~2 с).");
        }

        void drill_disconnect()
        {
            if (drill_unit == null) return;
            drill_unit.StopLog();
            drill_unit.Disconnect();
            drill_unit = null;
            drill_on_target = false;
            drill_after_tare = null;
            drill_lab_conn.Text = "не подключён";
        }

        bool drill_check()
        {
            if (drill_unit != null && drill_unit.IsConnected) return true;
            drill_log("Сверлильный узел не подключён");
            return false;
        }

        // ---------------- настройки ----------------
        void drill_read_cfg()
        {
            var c = drill_cfg;
            c.StepsPerMm = (double)drill_num_spm.Value; c.VMax = (double)drill_num_vmax.Value; c.Accel = (double)drill_num_acc.Value;
            c.Travel = (double)drill_num_travel.Value; c.HomeV = (double)drill_num_homev.Value; c.Backoff = (double)drill_num_backoff.Value;
            c.EndInv = drill_chk_endinv.Checked; c.DirInv = drill_chk_dirinv.Checked; c.AdcRate = drill_cb_adc_rate.SelectedIndex;
            c.FMaxG = (double)drill_num_fmax.Value; c.BtDropPct = (double)drill_num_btdrop.Value; c.BtMinG = (double)drill_num_btmin.Value;
            c.DwellMs = (int)drill_num_dwell.Value; c.SpinMs = (int)drill_num_spinms.Value; c.WatchdogMs = (int)drill_num_wd.Value;
            c.DepthMm = (double)drill_num_depth.Value; c.FeedMmS = (double)drill_num_feed.Value; c.Pwm = (int)drill_num_pwm.Value;
            c.AutoTare = drill_chk_autotare.Checked; c.ShowArrow3d = drill_chk_arrow.Checked;
            c.ArrowMmPer100g = (double)drill_num_arrow.Value; c.DisplayTauS = (double)drill_num_tau.Value;
        }

        void drill_cfg_from_ui_quiet()
        {
            try { drill_read_cfg(); drill_cfg.Save(); } catch { }
        }

        void drill_send_cfg()
        {
            if (!drill_check()) return;
            foreach (var cmd in drill_cfg.ToCommands()) { drill_unit.Send(cmd); System.Threading.Thread.Sleep(5); }
            drill_log("Настройки отправлены в узел");
        }

        /// <summary>после перезагрузки прошивки (READY): настройки из UI-потока</summary>
        void drill_send_cfg_async()
        {
            BeginInvoke((Action)(() =>
            {
                drill_lab_conn.Text = drill_unit?.Port + ": подключён";
                drill_read_cfg();
                drill_send_cfg();
            }));
        }

        // ---------------- события узла ----------------
        void drill_on_event(string ev)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => drill_on_event(ev))); return; }
            drill_log("EV " + ev);
            var p = ev.Split(' ');
            if (p[0] == "TARED" && p.Length >= 3)
            {
                long.TryParse(p[1], out drill_cfg.Off0);
                long.TryParse(p[2], out drill_cfg.Off1);
                drill_cfg.Save();
                drill_force_panel?.Clear();
                var next = drill_after_tare;
                drill_after_tare = null;
                next?.Invoke();
            }
            else if (p[0] == "DRILL_END")
            {
                // DRILL_END причина глубина пик
                var reason = p.Length > 1 ? p[1] : "";
                string txt = "Сверление завершено: " + drill_reason_text(reason);
                if (p.Length >= 4)
                {
                    txt += ", ход подачи " + p[2] + " мм, пик усилия " + p[3] + (drill_cfg.Calibrated ? " г" : " отсч.");
                    if (drill_on_target && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double feed))
                        txt += "; кончик дошёл до " + Math.Round(drill_tip_start + feed, 2) + " мм от точки входа";
                }
                drill_log(txt);
                navig_exec_status(txt);
                drill_on_target = false;
                if (drill_unit != null && drill_unit.Logging) { drill_log("Записано: " + drill_unit.LogPath); drill_unit.StopLog(); }
            }
            else if (p[0] == "STOPPED" || p[0] == "WDOG" || p[0] == "ERR")
            {
                drill_on_target = false;
                drill_after_tare = null;
                if (p[0] != "ERR" && drill_unit != null && drill_unit.Logging) drill_unit.StopLog();
            }
        }

        void drill_on_line(string line)
        {
            if (line.StartsWith("OK ")) return;
            if (InvokeRequired) { BeginInvoke((Action)(() => drill_on_line(line))); return; }
            drill_log(line);
            if (line.StartsWith("ERR DRILL"))
            {
                drill_on_target = false;
                if (drill_unit != null && drill_unit.Logging) drill_unit.StopLog();
                navig_exec_status("Узел отказался сверлить: " + line);
            }
            else if (line.StartsWith("ERR TARE")) drill_after_tare = null;
        }

        static string drill_reason_text(string r)
        {
            switch (r)
            {
                case "DONE": return "глубина достигнута";
                case "FORCE": return "ПРЕДЕЛ УСИЛИЯ, отвод";
                case "BREAKTHROUGH": return "провал (выход сверла), отвод";
                case "ABORT": return "прервано, отвод";
                case "WDOG": return "обрыв связи, отвод";
            }
            return r;
        }

        void drill_log(string s)
        {
            if (drill_tb_log == null) { Console.WriteLine("drill: " + s); return; }
            if (drill_tb_log.InvokeRequired) { drill_tb_log.BeginInvoke((Action)(() => drill_log(s))); return; }
            Console.WriteLine("drill: " + s);
            drill_tb_log.AppendText(DateTime.Now.ToString("HH:mm:ss ") + s + Environment.NewLine);
            if (drill_tb_log.TextLength > 60000) drill_tb_log.Text = drill_tb_log.Text.Substring(30000);
        }

        // ---------------- калибровка тензодатчиков (граммы) ----------------
        void drill_cal_start()
        {
            if (!drill_check()) return;
            lock (drill_cal_samples) drill_cal_samples.Clear();
            drill_cal_until = DateTime.Now.AddSeconds(1);
            drill_log("Калибровка (" + drill_cb_cal_mode.SelectedItem + "): усреднение 1 с...");
        }

        void drill_cal_tick(DrillUnit.Telemetry t)
        {
            if (drill_cal_until == DateTime.MinValue) return;
            if (DateTime.Now < drill_cal_until)
            {
                lock (drill_cal_samples) drill_cal_samples.Add(new double[] { t.Raw0, t.Raw1 });
                return;
            }
            drill_cal_until = DateTime.MinValue;
            double m0, m1;
            lock (drill_cal_samples)
            {
                if (drill_cal_samples.Count < 5) { drill_log("Калибровка: мало данных от АЦП"); return; }
                m0 = drill_cal_samples.Average(a => a[0]);
                m1 = drill_cal_samples.Average(a => a[1]);
            }
            double c0 = m0 - drill_cfg.Off0, c1 = m1 - drill_cfg.Off1;
            double g = (double)drill_num_cal_g.Value;
            var ci = CultureInfo.InvariantCulture;
            int mode = drill_cb_cal_mode.SelectedIndex;
            if (mode == 0)
            {
                // датчики параллельно: груз делится между ними; один коэффициент на сумму модулей,
                // знак каждого канала - по его отклику (мост, подключённый наоборот, исправляется сам)
                double sum = Math.Abs(c0) + Math.Abs(c1);
                if (sum < 50) { drill_log("Калибровка: отклик " + Math.Round(sum) + " отсчётов - слишком мал (не тарировано или нет нагрузки?)"); return; }
                double k = g / sum;
                drill_cfg.Kg0 = Math.Sign(c0 == 0 ? 1 : c0) * k;
                drill_cfg.Kg1 = Math.Sign(c1 == 0 ? 1 : c1) * k;
                string share = "доля канала 1: " + Math.Round(100 * Math.Abs(c0) / sum) + " %, канала 2: " + Math.Round(100 * Math.Abs(c1) / sum) + " %";
                drill_log("Калибровка оси: отклики " + Math.Round(c0) + " и " + Math.Round(c1) + " отсчётов на " + g + " г -> K1 = " +
                    drill_cfg.Kg0.ToString("G6", ci) + ", K2 = " + drill_cfg.Kg1.ToString("G6", ci) + " г/отсчёт (" + share + ")");
                if (Math.Abs(c0) < 0.1 * sum || Math.Abs(c1) < 0.1 * sum)
                    drill_log("Внимание: один датчик почти не нагружен - проверь его крепление и подключение");
                if (Math.Sign(c0) != Math.Sign(c1) && Math.Abs(c0) > 0.1 * sum && Math.Abs(c1) > 0.1 * sum)
                    drill_log("Мосты подключены с разной полярностью - учтено знаком коэффициента");
            }
            else
            {
                double c = mode == 1 ? c0 : c1;
                if (Math.Abs(c) < 50) { drill_log("Калибровка: отклик " + Math.Round(c) + " отсчётов - слишком мал"); return; }
                if (mode == 1) drill_cfg.Kg0 = g / c; else drill_cfg.Kg1 = g / c;
                drill_log("Калибровка канала " + mode + ": " + Math.Round(c) + " отсчётов на " + g + " г -> K = " + (g / c).ToString("G6", ci) + " г/отсчёт");
            }
            drill_cfg.Save();
            drill_unit?.Set("K0", drill_cfg.Kg0);
            drill_unit?.Set("K1", drill_cfg.Kg1);
            drill_force_panel?.Clear();
        }

        // ---------------- сверление ----------------
        bool drill_ready_to_drill(out DrillUnit.Telemetry t)
        {
            t = null;
            if (!drill_check()) return false;
            t = drill_unit.Last;
            if (t == null || (DateTime.Now - t.Time).TotalMilliseconds > 500) { drill_log("Нет телеметрии от узла"); return false; }
            if (!t.Homed) { drill_log("Подача не в нуле: сначала хоминг"); return false; }
            if (!t.MotorOn) { drill_log("Мотор подачи отпущен: включите его и сделайте хоминг"); return false; }
            if (t.State != DrillUnit.State.Idle) { drill_log("Узел занят: " + DrillUnit.StateText(t.State)); return false; }
            if (!drill_cfg.Calibrated) drill_log("Внимание: тензодатчики не откалиброваны - пределы усилия в отсчётах АЦП");
            // в узле должны быть те же пределы усилия, что на экране
            drill_read_cfg();
            drill_cfg.Save();
            drill_send_cfg();
            return true;
        }

        /// <summary>авто-тарировка (если включена и сверло не касается), затем запуск</summary>
        bool drill_tare_first(Action start)
        {
            if (!drill_cfg.AutoTare) return false;
            drill_after_tare = start;
            drill_tare_deadline = DateTime.Now.AddSeconds(3);
            drill_unit.Tare();
            drill_log("Тарировка перед сверлением...");
            return true;
        }

        void drill_start_log(string tag)
        {
            if (drill_chk_log == null || !drill_chk_log.Checked) return;
            try
            {
                var dir = Path.Combine(Directory.GetCurrentDirectory(), "drill_logs");
                Directory.CreateDirectory(dir);
                drill_unit.StartLog(Path.Combine(dir, "drill_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + tag + ".csv"));
            }
            catch (Exception e) { drill_log("Не удалось открыть файл записи: " + e.Message); }
        }

        void drill_manual_start(bool tared)
        {
            if (!drill_ready_to_drill(out var t)) return;
            double depth = drill_cfg.DepthMm;
            if (t.PosMm + depth > drill_cfg.Travel) { drill_log("Не хватает хода подачи: " + Math.Round(t.PosMm, 2) + " + " + depth + " > " + drill_cfg.Travel + " мм"); return; }
            if (!tared && drill_tare_first(() => drill_manual_start(true))) return;
            drill_on_target = false;
            drill_peak_f = 0;
            drill_start_log("manual");
            drill_unit.Drill(depth, drill_cfg.FeedMmS, drill_cfg.Pwm);
            drill_log("Сверление без навигации: " + depth + " мм от текущего положения, " + drill_cfg.FeedMmS + " мм/с, ШИМ " + drill_cfg.Pwm);
        }

        /// <summary>кончик сверла относительно точки входа (мм, + вглубь) или NaN, если робот не стоит на оси цели</summary>
        double drill_tip_from_entry(DrillUnit.Telemetry t)
        {
            if (exec_plan == null || exec_stage != ExecStage.Target || t == null) return double.NaN;
            return navig_exec_cur_off() + t.PosMm;
        }

        void drill_on_target_start(bool tared)
        {
            if (!drill_ready_to_drill(out var t)) return;
            if (exec_plan == null || exec_stage != ExecStage.Target)
            {
                drill_log("Робот не на цели: на вкладке выполнения выберите цель, шаг 1 (подход) и шаг 2 (ввод по оси).");
                return;
            }
            if (exec_ins_active) { drill_log("Робот ещё едет по оси - дождитесь окончания шага 2"); return; }
            var cs = navig_system?.robot?.cart_servo;
            if (cs == null || !cs.IsRunning) { drill_log("Ведение робота не запущено (шаг 2)"); return; }

            double tip = drill_tip_from_entry(t);
            double depth = drill_cfg.DepthMm;
            double feed = depth - tip;
            if (feed <= 0.05) { drill_log("Кончик уже на " + Math.Round(tip, 2) + " мм от входа, заданная глубина " + depth + " мм - сверлить нечего"); return; }
            if (t.PosMm + feed > drill_cfg.Travel)
            {
                drill_log("Не хватает хода подачи: нужно " + Math.Round(feed, 2) + " мм, свободно " + Math.Round(drill_cfg.Travel - t.PosMm, 2) +
                    " мм. Подведите робот ближе (глубина на шаге 2 ближе к 0).");
                return;
            }
            if (!tared && drill_cfg.AutoTare)
            {
                if (tip > -0.5) drill_log("Кончик у точки входа или в материале (" + Math.Round(tip, 2) + " мм) - тарировка перед сверлением пропущена, ноль прежний");
                else if (drill_tare_first(() => drill_on_target_start(true))) return;
            }
            drill_on_target = true;
            drill_tip_start = tip;
            drill_peak_f = 0;
            drill_start_log(exec_plan.name ?? "target");
            drill_unit.Drill(feed, drill_cfg.FeedMmS, drill_cfg.Pwm);
            var msg = "Сверление на цели " + exec_plan.name + ": кончик " + Math.Round(tip, 2) + " мм от входа -> " + depth +
                " мм, ход подачи " + Math.Round(feed, 2) + " мм, " + drill_cfg.FeedMmS + " мм/с, ШИМ " + drill_cfg.Pwm +
                (checkBox_exec_track != null && checkBox_exec_track.Checked ? ", слежение включено" : "");
            drill_log(msg);
            navig_exec_status(msg);
        }

        // ---------------- такт интерфейса ----------------
        void drill_ui_tick()
        {
            if (drill_lab_status == null) return;
            var t = drill_unit?.Last;
            if (t != null) drill_cal_tick(t);

            if (drill_after_tare != null && DateTime.Now > drill_tare_deadline)
            {
                drill_after_tare = null;
                drill_log("Тарировка не завершилась (АЦП не отвечает?) - сверление не запущено");
            }

            // робот ушёл с оси или остановлен во время сверления на цели - прервать (сверло выходит отводом подачи)
            if (drill_on_target && t != null && (t.State == DrillUnit.State.Spinup || t.State == DrillUnit.State.Feed || t.State == DrillUnit.State.Dwell))
            {
                var cs = navig_system?.robot?.cart_servo;
                if (exec_stage != ExecStage.Target || cs == null || !cs.IsRunning)
                {
                    drill_unit.Abort();
                    drill_on_target = false;
                    drill_log("Робот остановлен или ушёл с цели во время сверления - сверление прервано, отвод");
                    navig_exec_status("Сверление прервано: робот остановлен или ушёл с цели");
                }
            }

            bool stale = t == null || (DateTime.Now - t.Time).TotalMilliseconds > 500;
            drill_update_arrow3d(stale ? null : t);

            if (t == null)
            {
                drill_lab_status.Text = drill_unit == null ? "Узел не подключён" : "Нет телеметрии";
                return;
            }
            if (t.Drilling) drill_peak_f = Math.Max(drill_peak_f, t.F);
            string unit = drill_cfg.Calibrated ? " г" : " отсч.";
            if (t.Time != drill_last_push)
            {
                drill_last_push = t.Time;
                drill_force_panel.Calibrated = drill_cfg.Calibrated;
                drill_force_panel.Limit = drill_cfg.FMaxG;
                drill_force_panel.Push(t.Time, t.Fd);
            }
            double tip = drill_tip_from_entry(t);
            var ci = CultureInfo.InvariantCulture;
            drill_lab_status.Text =
                (stale ? "!!! НЕТ СВЯЗИ (телеметрия устарела)\n" : "") +
                "Состояние: " + DrillUnit.StateText(t.State) + (t.Homed ? "" : "   [не в нуле - нужен хоминг]") +
                (t.MotorOn ? "   мотор подачи: держит" : "   мотор подачи: ОТПУЩЕН") + "\n" +
                "Подача: " + t.PosMm.ToString("0.000", ci) + " мм из " + drill_cfg.Travel.ToString("0.#", ci) +
                "   концевик: " + (t.EndStop ? "СРАБОТАЛ" : "свободен") + "   шпиндель ШИМ: " + t.Pwm + "\n" +
                "Усилие на оси: " + t.Fd.ToString("0", ci) + unit + "   (датчик 1: " + t.F0d.ToString("0", ci) + ", датчик 2: " + t.F1d.ToString("0", ci) + ")" +
                "   пик при сверлении: " + drill_peak_f.ToString("0", ci) + unit + "\n" +
                "АЦП: " + (t.AdcOk ? "ok" : "НЕТ ОТВЕТА") + "   raw " + t.Raw0 + " / " + t.Raw1 +
                (drill_cfg.Calibrated ? "" : "   [не откалибровано - нужна калибровка грузом]") + "\n" +
                (double.IsNaN(tip) ? "Навигация: робот не на цели (шаг 2 не выполнен)" :
                    "Кончик относительно точки входа " + exec_plan.name + ": " + tip.ToString("0.00", ci) + " мм (+ вглубь)") +
                (drill_unit.Logging ? "   запись: " + Path.GetFileName(drill_unit.LogPath) : "");
        }

        /// <summary>стрелка усилия у кончика сверла в 3D-сцене навигации</summary>
        void drill_update_arrow3d(DrillUnit.Telemetry t)
        {
            var rb = navig_system?.robot;
            if (rb == null) return;
            bool show = t != null && drill_chk_arrow != null && drill_chk_arrow.Checked;
            double len = show ? t.Fd * (double)drill_num_arrow.Value / 100.0 : 0;
            double tip = t != null ? t.PosMm : 0;
            rb.feed_pos_mm = tip;                    // модель инструмента: каретка и сверло по подаче
            bool changed = show != rb.force_arrow_visible || Math.Abs(len - rb.force_arrow_len_mm) > 0.5 || Math.Abs(tip - rb.force_arrow_tip_mm) > 0.2;
            rb.force_arrow_visible = show;
            rb.force_arrow_len_mm = len;
            rb.force_arrow_tip_mm = tip;
            if (changed && navig_vision?.IsConnected != true) glControl1?.Invalidate();
        }
    }

    /// <summary>усилие на оси: крупное число, вектор (стрелка вдоль оси сверла) и график за последние секунды</summary>
    public class DrillForcePanel : WF.Panel
    {
        struct Sample { public DateTime T; public double F; }
        readonly List<Sample> hist = new List<Sample>();
        public double WindowS = 15;
        public double Limit;            // предел усилия (0 - нет)
        public bool Calibrated;
        double value;

        public DrillForcePanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.White;
            BorderStyle = WF.BorderStyle.FixedSingle;
        }

        public void Push(DateTime t, double f)
        {
            value = f;
            hist.Add(new Sample { T = t, F = f });
            while (hist.Count > 0 && (t - hist[0].T).TotalSeconds > WindowS) hist.RemoveAt(0);
            Invalidate();
        }

        public void Clear() { hist.Clear(); Invalidate(); }

        protected override void OnPaint(WF.PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var ci = CultureInfo.InvariantCulture;
            string unit = Calibrated ? "г" : "отсч.";
            int w = ClientSize.Width, h = ClientSize.Height;
            bool over = Limit > 0 && value > Limit;
            bool near = Limit > 0 && value > 0.8 * Limit;
            var col = over ? Color.FromArgb(210, 40, 40) : near ? Color.FromArgb(230, 140, 0) : Color.FromArgb(30, 120, 60);

            // ---- число ----
            using (var fBig = new Font("Segoe UI", 26F, FontStyle.Bold))
            using (var fSm = new Font("Segoe UI", 9F))
            using (var br = new SolidBrush(col))
            {
                g.DrawString(value.ToString("0", ci) + " " + unit, fBig, br, 8, 18);
                string dir = Math.Abs(value) < 1 ? "около нуля" : value > 0 ? "сжатие: материал давит на сверло" : "растяжение: сверло тянет";
                g.DrawString("усилие на оси", fSm, Brushes.DimGray, 10, 4);
                g.DrawString(dir, fSm, Brushes.DimGray, 10, 70);
                if (Limit > 0) g.DrawString("предел " + Limit.ToString("0", ci) + " " + unit, fSm, Brushes.DimGray, 10, 90);
            }

            // ---- вектор вдоль оси сверла ----
            int ax0 = 230, ax1 = 470, ay = h / 2;
            int cx = (ax0 + ax1) / 2;
            double vmax = Math.Max(Math.Max(Limit, 100), hist.Count > 0 ? hist.Max(s => Math.Abs(s.F)) : 0) * 1.1;
            using (var pAxis = new Pen(Color.Silver, 1))
            using (var fSm = new Font("Segoe UI", 8F))
            {
                g.DrawLine(pAxis, ax0, ay, ax1, ay);
                g.DrawLine(pAxis, cx, ay - 30, cx, ay + 30);
                g.DrawString("кончик", fSm, Brushes.Gray, cx - 18, ay + 32);
                g.DrawString("← к фланцу", fSm, Brushes.Gray, ax0, ay + 32);
                g.DrawString("вглубь →", fSm, Brushes.Gray, ax1 - 50, ay + 32);
                if (Limit > 0)
                {
                    float lx = (float)(cx - (ax1 - cx) * Limit / vmax);
                    using (var pl = new Pen(Color.FromArgb(210, 40, 40), 1) { DashStyle = DashStyle.Dash })
                        g.DrawLine(pl, lx, ay - 26, lx, ay + 26);
                }
            }
            // сила, действующая на сверло: при сжатии направлена от кончика назад к фланцу
            double len = (ax1 - cx) * Math.Min(1.0, Math.Abs(value) / vmax);
            if (len > 2)
            {
                float sgn = value > 0 ? -1 : 1;
                float x2 = (float)(cx + sgn * len);
                float head = (float)Math.Min(14, len);
                using (var pv = new Pen(col, 6))
                    g.DrawLine(pv, cx, ay, x2 - sgn * head, ay);
                using (var bh = new SolidBrush(col))
                    g.FillPolygon(bh, new[] { new System.Drawing.PointF(x2, ay), new System.Drawing.PointF(x2 - sgn * head, ay - 9), new System.Drawing.PointF(x2 - sgn * head, ay + 9) });
            }

            // ---- график ----
            int gx0 = 490, gx1 = w - 8, gy0 = 8, gy1 = h - 18;
            g.DrawRectangle(Pens.Gainsboro, gx0, gy0, gx1 - gx0, gy1 - gy0);
            double ymax = Math.Max(Math.Max(Limit * 1.1, 50), hist.Count > 0 ? hist.Max(s => s.F) * 1.1 : 0);
            double ymin = Math.Min(0, hist.Count > 0 ? hist.Min(s => s.F) * 1.1 : 0);
            if (ymax - ymin < 1) ymax = ymin + 1;
            float Y(double v) => (float)(gy1 - (v - ymin) / (ymax - ymin) * (gy1 - gy0));
            using (var fSm = new Font("Segoe UI", 8F))
            {
                g.DrawLine(Pens.Silver, gx0, Y(0), gx1, Y(0));
                g.DrawString(ymax.ToString("0", ci), fSm, Brushes.Gray, gx0 + 2, gy0);
                g.DrawString(WindowS.ToString("0", ci) + " с", fSm, Brushes.Gray, gx0 + 2, gy1 + 2);
                if (Limit > 0)
                    using (var pl = new Pen(Color.FromArgb(210, 40, 40), 1) { DashStyle = DashStyle.Dash })
                        g.DrawLine(pl, gx0, Y(Limit), gx1, Y(Limit));
            }
            if (hist.Count > 1)
            {
                var tEnd = hist[hist.Count - 1].T;
                var pts = hist.Select(s => new System.Drawing.PointF(
                    (float)(gx1 - (tEnd - s.T).TotalSeconds / WindowS * (gx1 - gx0)), Y(s.F))).ToArray();
                using (var pg = new Pen(Color.FromArgb(30, 90, 200), 1.6f))
                    g.DrawLines(pg, pts);
            }
        }
    }
}

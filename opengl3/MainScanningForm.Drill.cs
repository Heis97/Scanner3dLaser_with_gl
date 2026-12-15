using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using WF = System.Windows.Forms;

namespace opengl3
{
    /// <summary>
    /// Вкладка "Сверлильный узел" в навигации: подключение узла, ручное управление, тарировка и калибровка тензодатчиков,
    /// настройки и сверление на цели после ввода инструмента по оси (вкладка "Выполнение целевых позиций", шаг 2).
    ///
    /// Инструмент во фланце (поле на вкладке выполнения) = кончик сверла при подаче в нуле (после хоминга).
    /// Подача двигает сверло вдоль оси Z инструмента, поэтому кончик относительно точки входа = смещение робота по оси + положение подачи.
    /// </summary>
    public partial class MainScanningForm
    {
        DrillUnit drill_unit;
        DrillSettings drill_cfg;
        WF.TabPage tabPage_drill_unit;
        WF.ComboBox drill_cb_port, drill_cb_cal_ch, drill_cb_adc_rate;
        WF.Label drill_lab_status, drill_lab_conn;
        WF.TextBox drill_tb_log;
        WF.NumericUpDown drill_num_jog_v, drill_num_move_mm, drill_num_spin, drill_num_cal_g;
        WF.NumericUpDown drill_num_depth, drill_num_feed, drill_num_pwm;
        WF.NumericUpDown drill_num_spm, drill_num_vmax, drill_num_acc, drill_num_travel, drill_num_homev, drill_num_backoff;
        WF.NumericUpDown drill_num_fmax, drill_num_btdrop, drill_num_btmin, drill_num_dwell, drill_num_spinms, drill_num_wd;
        WF.CheckBox drill_chk_endinv, drill_chk_dirinv, drill_chk_log;
        WF.Timer drill_ui_timer;

        /// <summary>сверление запущено кнопкой "на цели": следим, чтобы робот оставался на оси</summary>
        bool drill_on_target;
        double drill_peak_f;
        double drill_tip_start;                 // кончик относительно точки входа в момент запуска (на цели)
        readonly List<double[]> drill_cal_samples = new List<double[]>();
        DateTime drill_cal_until = DateTime.MinValue;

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
                    Location = new Point(nx, ny), Size = new Size(90, 22), Minimum = (decimal)min, Maximum = (decimal)max,
                    DecimalPlaces = dec, Increment = (decimal)inc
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

            drill_lab_status = new WF.Label { Location = new Point(x, y), Size = new Size(860, 128), Font = new Font("Consolas", 9F), BorderStyle = WF.BorderStyle.FixedSingle };
            tab.Controls.Add(drill_lab_status);
            y += 136;

            // ---- аварийные и основные ----
            var bstop = B("СТОП", x, y, 140, (s, e) => { drill_unit?.Stop(); drill_on_target = false; }, 50);
            bstop.BackColor = Color.FromArgb(220, 60, 60); bstop.ForeColor = Color.White; bstop.Font = new Font(bstop.Font.FontFamily, 12F, FontStyle.Bold);
            B("Прервать (отвод)", x + 150, y, 150, (s, e) => drill_unit?.Abort(), 50);
            B("Хоминг (концевик)", x + 310, y, 150, (s, e) => { if (drill_check()) drill_unit.Home(); }, 50);
            B("Ноль здесь (без концевика)", x + 470, y, 190, (s, e) => { if (drill_check()) drill_unit.Zero(); }, 50);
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

            // ---- тензодатчики ----
            B("Тарировать (ноль усилия)", x, y - 2, 200, (s, e) => { if (drill_check()) drill_unit.Tare(); });
            L("Груз, г", x + 215, y, 55);
            drill_num_cal_g = N(x + 270, y, 500, 1, 100000, 0, 10);
            drill_cb_cal_ch = new WF.ComboBox { Location = new Point(x + 370, y), Size = new Size(110, 22), DropDownStyle = WF.ComboBoxStyle.DropDownList };
            drill_cb_cal_ch.Items.AddRange(new object[] { "AIN0-AIN1", "AIN2-AIN3" });
            drill_cb_cal_ch.SelectedIndex = 0;
            tab.Controls.Add(drill_cb_cal_ch);
            B("Калибровать K по грузу", x + 490, y - 2, 180, (s, e) => drill_cal_start());
            y += 30;
            L("Калибровка: тарировать без нагрузки, затем нагрузить сверло грузом по оси подачи (как при сверлении) и нажать кнопку - 1 с усреднения.", x, y, 860).Height = 34;
            y += 42;

            // ---- сверление ----
            L("Глубина от точки входа, мм", x, y, 180);
            drill_num_depth = N(x + 185, y, drill_cfg.DepthMm, 0.1, 500, 2, 0.5);
            L("Подача, мм/с", x + 290, y, 90);
            drill_num_feed = N(x + 380, y, drill_cfg.FeedMmS, 0.01, 50, 2, 0.1);
            L("ШИМ шпинделя", x + 485, y, 100);
            drill_num_pwm = N(x + 585, y, drill_cfg.Pwm, -255, 255);
            y += 32;
            B("3. Сверлить на цели (после шага 2 на вкладке выполнения)", x, y, 420, (s, e) => drill_on_target_start(), 40);
            B("Сверлить на глубину от текущего положения (без навигации)", x + 430, y, 430, (s, e) => drill_manual_start(), 40);
            y += 48;
            drill_chk_log = C("Писать телеметрию сверления в CSV (папка drill_logs)", x, y, 500, true);
            y += 32;

            // ---- настройки ----
            L("Настройки узла (отправляются при подключении и кнопкой ниже):", x, y, 600);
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
            L("Предел усилия, Н (0 - выкл)", x, y); drill_num_fmax = N(x + 190, y, drill_cfg.FMax, 0, 100000, 2, 1);
            L("Провал: падение от пика, %", c2, y); drill_num_btdrop = N(c2 + 190, y, drill_cfg.BtDropPct, 0, 99, 0, 5);
            L("Провал: мин. пик, Н", c3, y, 180); drill_num_btmin = N(c3 + 180, y, drill_cfg.BtMin, 0, 100000, 2, 1);
            y += 28;
            L("Выдержка на глубине, мс", x, y); drill_num_dwell = N(x + 190, y, drill_cfg.DwellMs, 0, 60000, 0, 50);
            L("Разгон шпинделя, мс", c2, y); drill_num_spinms = N(c2 + 190, y, drill_cfg.SpinMs, 0, 10000, 0, 50);
            L("Сторож связи, мс", c3, y, 180); drill_num_wd = N(c3 + 180, y, drill_cfg.WatchdogMs, 0, 10000, 0, 50);
            y += 32;
            B("Применить и сохранить настройки", x, y, 260, (s, e) => { drill_read_cfg(); drill_cfg.Save(); drill_send_cfg(); });
            B("Прочитать настройки из узла", x + 270, y, 220, (s, e) => drill_unit?.Send("GET"));
            y += 40;

            drill_tb_log = new WF.TextBox { Location = new Point(x, y), Size = new Size(860, 170), Multiline = true, ReadOnly = true, ScrollBars = WF.ScrollBars.Vertical, Font = new Font("Consolas", 8.5F) };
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
            var d = new DrillUnit();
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
            c.FMax = (double)drill_num_fmax.Value; c.BtDropPct = (double)drill_num_btdrop.Value; c.BtMin = (double)drill_num_btmin.Value;
            c.DwellMs = (int)drill_num_dwell.Value; c.SpinMs = (int)drill_num_spinms.Value; c.WatchdogMs = (int)drill_num_wd.Value;
            c.DepthMm = (double)drill_num_depth.Value; c.FeedMmS = (double)drill_num_feed.Value; c.Pwm = (int)drill_num_pwm.Value;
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
            }
            else if (p[0] == "DRILL_END")
            {
                // DRILL_END причина глубина пик
                var reason = p.Length > 1 ? p[1] : "";
                string txt = "Сверление завершено: " + drill_reason_text(reason);
                if (p.Length >= 4)
                {
                    txt += ", ход подачи " + p[2] + " мм, пик усилия " + p[3];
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

        // ---------------- калибровка тензодатчиков ----------------
        void drill_cal_start()
        {
            if (!drill_check()) return;
            lock (drill_cal_samples) drill_cal_samples.Clear();
            drill_cal_until = DateTime.Now.AddSeconds(1);
            drill_log("Калибровка " + drill_cb_cal_ch.SelectedItem + ": усреднение 1 с...");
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
            int ch = drill_cb_cal_ch.SelectedIndex;
            double mean;
            lock (drill_cal_samples)
            {
                if (drill_cal_samples.Count < 5) { drill_log("Калибровка: мало данных от АЦП"); return; }
                mean = drill_cal_samples.Average(a => a[ch]);
            }
            double counts = mean - (ch == 0 ? drill_cfg.Off0 : drill_cfg.Off1);
            if (Math.Abs(counts) < 50) { drill_log("Калибровка: сигнал " + Math.Round(counts) + " отсчётов - слишком мал (не тарировано или нет нагрузки?)"); return; }
            double force_n = (double)drill_num_cal_g.Value / 1000.0 * 9.80665;
            double k = force_n / counts;
            if (ch == 0) drill_cfg.K0 = k; else drill_cfg.K1 = k;
            drill_cfg.Save();
            drill_unit?.Set(ch == 0 ? "K0" : "K1", k);
            drill_log("Калибровка " + drill_cb_cal_ch.SelectedItem + ": " + Math.Round(counts) + " отсчётов на " + Math.Round(force_n, 3) +
                " Н -> K = " + k.ToString("G6", CultureInfo.InvariantCulture) + " Н/отсчёт (сохранено)");
        }

        // ---------------- сверление ----------------
        bool drill_ready_to_drill(out DrillUnit.Telemetry t)
        {
            t = null;
            if (!drill_check()) return false;
            t = drill_unit.Last;
            if (t == null || (DateTime.Now - t.Time).TotalMilliseconds > 500) { drill_log("Нет телеметрии от узла"); return false; }
            if (!t.Homed) { drill_log("Подача не в нуле: сначала хоминг"); return false; }
            if (t.State != DrillUnit.State.Idle) { drill_log("Узел занят: " + DrillUnit.StateText(t.State)); return false; }
            // в узле должны быть те же пределы усилия, что на экране
            drill_read_cfg();
            drill_cfg.Save();
            drill_send_cfg();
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

        void drill_manual_start()
        {
            if (!drill_ready_to_drill(out var t)) return;
            double depth = drill_cfg.DepthMm;
            if (t.PosMm + depth > drill_cfg.Travel) { drill_log("Не хватает хода подачи: " + Math.Round(t.PosMm, 2) + " + " + depth + " > " + drill_cfg.Travel + " мм"); return; }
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

        void drill_on_target_start()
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

            if (t == null)
            {
                drill_lab_status.Text = drill_unit == null ? "Узел не подключён" : "Нет телеметрии";
                return;
            }
            if (t.Drilling) drill_peak_f = Math.Max(drill_peak_f, t.F);
            bool stale = (DateTime.Now - t.Time).TotalMilliseconds > 500;
            double tip = drill_tip_from_entry(t);
            var ci = CultureInfo.InvariantCulture;
            drill_lab_status.Text =
                (stale ? "!!! НЕТ СВЯЗИ (телеметрия устарела)\n" : "") +
                "Состояние: " + DrillUnit.StateText(t.State) + (t.Homed ? "" : "   [не в нуле - нужен хоминг]") + "\n" +
                "Подача: " + t.PosMm.ToString("0.000", ci) + " мм из " + drill_cfg.Travel.ToString("0.#", ci) +
                "   концевик: " + (t.EndStop ? "СРАБОТАЛ" : "свободен") + "   шпиндель ШИМ: " + t.Pwm + "\n" +
                "Усилие: канал 1 " + t.F0.ToString("0.00", ci) + "   канал 2 " + t.F1.ToString("0.00", ci) +
                "   сумма " + t.F.ToString("0.00", ci) + (drill_cfg.K0 == 1 && drill_cfg.K1 == 1 ? " (отсчёты, не откалибровано)" : " Н") +
                "   пик " + drill_peak_f.ToString("0.00", ci) + "\n" +
                "АЦП: " + (t.AdcOk ? "ok" : "НЕТ ОТВЕТА") + "   raw " + t.Raw0 + " / " + t.Raw1 + "\n" +
                (double.IsNaN(tip) ? "Навигация: робот не на цели (шаг 2 не выполнен)" :
                    "Кончик относительно точки входа " + exec_plan.name + ": " + tip.ToString("0.00", ci) + " мм (+ вглубь)") +
                (drill_unit.Logging ? "\nЗапись: " + Path.GetFileName(drill_unit.LogPath) : "");
        }
    }
}

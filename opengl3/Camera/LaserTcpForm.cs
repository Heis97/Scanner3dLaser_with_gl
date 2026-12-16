using System;
using System.Drawing;
using System.Windows.Forms;

namespace opengl3
{
    /// <summary>
    /// Калибровка TCP лазером на роботе (PulseApp) из основного ПО: запуск, проверка поз, «Продолжить»/«Отмена»,
    /// стоп и ход калибровки. Команды - "laser_tcp start|check|go|cancel|stop|state" по порту удалённого управления;
    /// ответы - "laser_tcp состояние|текст", ход - "laser_log текст".
    /// </summary>
    public class LaserTcpForm : Form
    {
        readonly NavigRobotClient robot;
        readonly Action accept_tool;
        readonly Button b_check, b_start, b_stop, b_go, b_cancel, b_accept;
        readonly CheckBox chk_auto;
        readonly Label lab_state;
        readonly TextBox log;
        readonly Action<string> handler;
        bool waiting, running;

        public LaserTcpForm(NavigRobotClient robot, Action accept_tool)
        {
            this.robot = robot;
            this.accept_tool = accept_tool;
            Text = "Калибровка TCP лазером (робот)";
            Size = new Size(820, 560);
            MinimumSize = new Size(640, 360);
            StartPosition = FormStartPosition.CenterParent;

            log = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Dock = DockStyle.Fill, Font = new Font("Consolas", 9F), BackColor = Color.White
            };
            Controls.Add(log);   // сначала заполняющий, потом верхняя панель (докуются в обратном порядке)

            var top = new Panel { Dock = DockStyle.Top, Height = 118 };
            Controls.Add(top);
            Button B(string text, int x, int y, int w, Action a)
            {
                var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, 32) };
                b.Click += (s, e) => a();
                top.Controls.Add(b);
                return b;
            }
            b_check = B("Проверить позы (без касаний)", 8, 6, 220, () => send("check"));
            b_start = B("Запустить калибровку", 234, 6, 180, start_click);
            b_stop = B("СТОП", 420, 6, 120, () => send("stop"));
            b_stop.BackColor = Color.FromArgb(220, 50, 40); b_stop.ForeColor = Color.White;
            b_stop.Font = new Font(b_stop.Font, FontStyle.Bold);
            b_go = B("Продолжить", 8, 42, 150, () => { waiting = false; send("go"); update_buttons(); });
            b_cancel = B("Отмена", 164, 42, 120, () => { waiting = false; send("cancel"); update_buttons(); });
            b_accept = B("Принять как инструмент", 300, 42, 190, () => accept_tool?.Invoke());
            chk_auto = new CheckBox { Text = "принимать автоматически после успешной калибровки", Location = new Point(500, 47), Size = new Size(300, 24), Checked = true };
            top.Controls.Add(chk_auto);
            lab_state = new Label { Location = new Point(8, 80), Size = new Size(790, 36), Font = new Font(Font, FontStyle.Bold), Text = "" };
            top.Controls.Add(lab_state);
            top.Resize += (s, e) => lab_state.Width = Math.Max(100, top.ClientSize.Width - 16);

            handler = line => { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => on_line(line))); } catch (Exception) { } };
            robot.ServiceLineReceived += handler;
            FormClosed += (s, e) => robot.ServiceLineReceived -= handler;
            Shown += (s, e) =>
            {
                append("Перед запуском: инструмент примерно вниз, кончик над лазерной системой; параметры - laser_tcp_config.json на роботе.");
                append("«Проверить позы» - проверка досягаемости и самопересечений без движения касаний.");
                if (robot.IsConnected) send("state"); else set_state("Робот не подключён (вкладка робота - «Подключить»)");
                update_buttons();
            };
        }

        void start_click()
        {
            if (MessageBox.Show(this, "Робот начнёт двигаться к лазерной системе и выполнит касания.\n" +
                "Кончик инструмента должен стоять примерно над системой, инструмент вниз, рядом никого.\n\nЗапустить калибровку?",
                "Калибровка TCP лазером", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            send("start");
        }

        void send(string cmd)
        {
            if (!robot.IsConnected) { set_state("Робот не подключён - команда не отправлена"); return; }
            robot.send_navig_robot(" laser_tcp " + cmd + "\n");
        }

        void append(string text)
        {
            if (log.TextLength > 400000) log.Text = log.Text.Substring(log.TextLength - 200000);
            log.AppendText(DateTime.Now.ToString("HH:mm:ss ") + text + Environment.NewLine);
        }

        void set_state(string text, Color? color = null)
        {
            lab_state.Text = text;
            lab_state.ForeColor = color ?? SystemColors.ControlText;
        }

        void update_buttons()
        {
            b_go.Enabled = waiting;
            b_cancel.Enabled = waiting;
            b_check.Enabled = !running;
            b_start.Enabled = !running;
            b_go.BackColor = waiting ? Color.FromArgb(120, 200, 120) : SystemColors.Control;
        }

        void on_line(string line)
        {
            if (line.StartsWith("laser_log "))
            {
                append(line.Substring("laser_log ".Length));
                return;
            }
            if (!line.StartsWith("laser_tcp ")) return;
            var body = line.Substring("laser_tcp ".Length).Trim();
            int k = body.IndexOf('|');
            var state = (k >= 0 ? body.Substring(0, k) : body).Trim();
            var text = k >= 0 ? body.Substring(k + 1).Trim() : "";
            switch (state)
            {
                case "started":
                    running = true; waiting = false;
                    set_state("Идёт: " + text);
                    break;
                case "busy":
                    running = true;
                    set_state("На роботе идёт калибровка");
                    break;
                case "wait":
                    running = true; waiting = true;
                    set_state("Робот над системой и ждёт: проверьте положение и нажмите «Продолжить» или «Отмена»", Color.DarkGreen);
                    append(">>> " + text);
                    System.Media.SystemSounds.Exclamation.Play();
                    break;
                case "stopping":
                    set_state(text, Color.DarkRed);
                    break;
                case "done_ok":
                    running = false; waiting = false;
                    set_state("Готово: " + text, Color.DarkGreen);
                    if (chk_auto.Checked) accept_tool?.Invoke();
                    break;
                case "done_check":
                case "done_axis":
                    running = false; waiting = false;
                    set_state(text, Color.DarkGreen);
                    break;
                case "stopped":
                    running = false; waiting = false;
                    set_state("Остановлено: " + text, Color.DarkRed);
                    break;
                case "done_err":
                    running = false; waiting = false;
                    set_state("Ошибка калибровки: " + text, Color.DarkRed);
                    break;
                case "err":
                    set_state("Не запущено: " + text, Color.DarkRed);
                    break;
                case "idle":
                    running = false; waiting = false;
                    set_state(text);
                    break;
                default:
                    set_state(body);
                    break;
            }
            if (state != "wait" && text != "" && state != "started") append("[" + state + "] " + text);
            update_buttons();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace opengl3
{
    /// <summary>
    /// Сверлильный узел на Arduino (прошивка Connection/DevicesArduino/drill_unit_1512):
    /// подача шаговиком (TMC2209, STEP/DIR) с оптическим концевиком, шпиндель - коллекторный мотор через BTS7960,
    /// усилие - два тензомоста через ADS1220. Текстовый протокол, 250000 бод, строки с '\n'.
    /// Положения - мм от нуля подачи (ноль = концевик + отскок), + в сторону детали.
    /// </summary>
    public class DrillUnit : DeviceArduino
    {
        public const int Baud = 250000;

        public enum State { Idle = 0, Move = 1, HomeSeek = 2, HomeBackoff = 3, Spinup = 4, Feed = 5, Dwell = 6, Retract = 7 }

        public static string StateText(State s)
        {
            switch (s)
            {
                case State.Idle: return "ожидание";
                case State.Move: return "перемещение";
                case State.HomeSeek: return "поиск концевика";
                case State.HomeBackoff: return "отъезд от концевика";
                case State.Spinup: return "разгон шпинделя";
                case State.Feed: return "подача (сверление)";
                case State.Dwell: return "выдержка на глубине";
                case State.Retract: return "отвод";
            }
            return s.ToString();
        }

        public class Telemetry
        {
            public double PosMm;
            public State State;
            public bool Homed, EndStop, AdcOk, Moving;
            public int Pwm;
            /// <summary>усилие каналов и суммарное (сглаженное), Н (или отсчёты, пока K = 1)</summary>
            public double F0, F1, F;
            public long Raw0, Raw1;
            public DateTime Time;
            public bool Drilling => State == State.Spinup || State == State.Feed || State == State.Dwell || State == State.Retract;
        }

        public event Action<string> EventReceived;      // "EV ..." без префикса
        public event Action<string> LineReceived;       // прочие строки: OK / ERR / CFG / HELP / READY
        public event Action<Telemetry> TelemetryReceived;
        public event Action Ready;                      // прошивка перезапустилась и готова принимать настройки

        readonly object _lock = new object();
        readonly object _write_lock = new object();
        readonly StringBuilder _buf = new StringBuilder();
        Telemetry _last;
        Timer _heartbeat;
        StreamWriter _log;
        readonly object _log_lock = new object();

        public string Port { get; private set; }
        public bool IsConnected => serialPort != null && serialPort.IsOpen;

        /// <summary>последняя телеметрия (копия) или null</summary>
        public Telemetry Last
        {
            get { lock (_lock) return _last == null ? null : (Telemetry)_last.MemberwiseCloneT(); }
        }

        public bool Connect(string port)
        {
            Disconnect();
            if (!connect(port, Baud)) return false;
            Port = port;
            serialPort.NewLine = "\n";
            serialPort.Encoding = Encoding.ASCII;
            serialPort.DataReceived += SerialPort_DataReceived;
            // PING держит сторожевой таймер прошивки; при обрыве связи узел сам прервёт сверление
            _heartbeat = new Timer(_ => Send("PING"), null, 500, 100);
            return true;
        }

        public void Disconnect()
        {
            _heartbeat?.Dispose();
            _heartbeat = null;
            if (serialPort == null) return;
            try
            {
                serialPort.DataReceived -= SerialPort_DataReceived;
                if (serialPort.IsOpen) { Send("STOP"); Thread.Sleep(20); }
                close();
            }
            catch (Exception e) { Console.WriteLine("drill: " + e.Message); }
            isConnected = false;
        }

        public bool Send(string line)
        {
            lock (_write_lock)
            {
                try
                {
                    if (serialPort == null || !serialPort.IsOpen) return false;
                    serialPort.Write(line + "\n");
                    if (line != "PING") LogLine("> " + line);
                    return true;
                }
                catch (Exception e)
                {
                    Console.WriteLine("drill send: " + e.Message);
                    return false;
                }
            }
        }

        static string F(double x) => x.ToString("0.#####", CultureInfo.InvariantCulture);

        public void Stop() => Send("STOP");
        public void Abort() => Send("ABORT");
        public void Home() => Send("HOME");
        public void Zero() => Send("ZERO");
        public void Tare() => Send("TARE");
        public void Move(double mm, double v = 0) => Send("MOVE " + F(mm) + (v > 0 ? " " + F(v) : ""));
        public void Jog(double v) => Send("JOG " + F(v));
        public void Spin(int pwm) => Send("SPIN " + pwm);
        /// <summary>цикл сверления: подача на depth мм от текущего положения со скоростью feed мм/с, затем отвод в точку начала</summary>
        public void Drill(double depth_mm, double feed_mm_s, int pwm) => Send("DRILL " + F(depth_mm) + " " + F(feed_mm_s) + " " + pwm);
        public void SetOffsets(long off0, long off1) => Send("OFFS " + off0 + " " + off1);
        public void Set(string key, double val) => Send("SET " + key + " " + F(val));

        // ---------------- приём ----------------
        void SerialPort_DataReceived(object sender, System.IO.Ports.SerialDataReceivedEventArgs e)
        {
            string chunk;
            try { chunk = serialPort.ReadExisting(); }
            catch { return; }
            var lines = new List<string>();
            lock (_buf)
            {
                _buf.Append(chunk);
                var all = _buf.ToString();
                int k = all.LastIndexOf('\n');
                if (k < 0) return;
                _buf.Clear();
                _buf.Append(all, k + 1, all.Length - k - 1);
                foreach (var l in all.Substring(0, k).Split('\n'))
                {
                    var s = l.Trim();
                    if (s.Length > 0) lines.Add(s);
                }
            }
            foreach (var l in lines) ParseLine(l);
        }

        void ParseLine(string line)
        {
            try
            {
                if (line.StartsWith("T "))
                {
                    var t = ParseTelemetry(line);
                    if (t == null) return;
                    lock (_lock) _last = t;
                    LogTelemetry(t);
                    TelemetryReceived?.Invoke(t);
                    return;
                }
                LogLine(line);
                if (line.StartsWith("EV ")) { EventReceived?.Invoke(line.Substring(3)); return; }
                if (line.StartsWith("READY")) Ready?.Invoke();
                LineReceived?.Invoke(line);
            }
            catch (Exception e) { Console.WriteLine("drill parse: " + e.Message + " | " + line); }
        }

        static Telemetry ParseTelemetry(string line)
        {
            var p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 10) return null;
            var ci = CultureInfo.InvariantCulture;
            int fl = int.Parse(p[3], ci);
            return new Telemetry
            {
                PosMm = long.Parse(p[1], ci) / 1000.0,
                State = (State)int.Parse(p[2], ci),
                Homed = (fl & 1) != 0,
                EndStop = (fl & 2) != 0,
                AdcOk = (fl & 4) != 0,
                Moving = (fl & 8) != 0,
                Pwm = int.Parse(p[4], ci),
                F0 = double.Parse(p[5], ci),
                F1 = double.Parse(p[6], ci),
                F = double.Parse(p[7], ci),
                Raw0 = long.Parse(p[8], ci),
                Raw1 = long.Parse(p[9], ci),
                Time = DateTime.Now
            };
        }

        // ---------------- запись в файл ----------------
        public string LogPath { get; private set; }
        public bool Logging { get { lock (_log_lock) return _log != null; } }

        public void StartLog(string path)
        {
            lock (_log_lock)
            {
                StopLogUnlocked();
                _log = new StreamWriter(path, false, Encoding.UTF8);
                _log.WriteLine("time;pos_mm;state;homed;endstop;pwm;f0;f1;f;raw0;raw1;event");
                LogPath = path;
            }
        }

        public void StopLog() { lock (_log_lock) StopLogUnlocked(); }

        void StopLogUnlocked()
        {
            if (_log == null) return;
            try { _log.Flush(); _log.Dispose(); } catch { }
            _log = null;
        }

        void LogTelemetry(Telemetry t)
        {
            lock (_log_lock)
            {
                if (_log == null) return;
                var ci = CultureInfo.InvariantCulture;
                _log.WriteLine(string.Join(";", t.Time.ToString("HH:mm:ss.fff"), t.PosMm.ToString("0.000", ci), (int)t.State,
                    t.Homed ? 1 : 0, t.EndStop ? 1 : 0, t.Pwm, t.F0.ToString("0.###", ci), t.F1.ToString("0.###", ci),
                    t.F.ToString("0.###", ci), t.Raw0, t.Raw1, ""));
            }
        }

        void LogLine(string s)
        {
            lock (_log_lock)
            {
                if (_log == null) return;
                _log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + ";;;;;;;;;;;" + s.Replace(';', ','));
            }
        }
    }

    static class DrillCloneExt
    {
        public static DrillUnit.Telemetry MemberwiseCloneT(this DrillUnit.Telemetry t)
        {
            return new DrillUnit.Telemetry
            {
                PosMm = t.PosMm, State = t.State, Homed = t.Homed, EndStop = t.EndStop, AdcOk = t.AdcOk, Moving = t.Moving,
                Pwm = t.Pwm, F0 = t.F0, F1 = t.F1, F = t.F, Raw0 = t.Raw0, Raw1 = t.Raw1, Time = t.Time
            };
        }
    }

    /// <summary>настройки сверлильного узла, файл "ключ=значение" рядом с программой</summary>
    public class DrillSettings
    {
        public string Port = "";
        public double StepsPerMm = 400, VMax = 5, Accel = 20, Travel = 50, HomeV = 3, Backoff = 1;
        public bool EndInv = false, DirInv = false;
        public double K0 = 1, K1 = 1;
        public long Off0 = 0, Off1 = 0;
        public double FMax = 0, BtDropPct = 0, BtMin = 0;
        public int DwellMs = 200, SpinMs = 300, WatchdogMs = 500, AdcRate = 4;
        // сверление
        public double DepthMm = 5, FeedMmS = 0.5;
        public int Pwm = 200;

        public static string DefaultPath => Path.Combine(Directory.GetCurrentDirectory(), "drill_unit_settings.txt");

        /// <summary>команды SET для прошивки</summary>
        public List<string> ToCommands()
        {
            var ci = CultureInfo.InvariantCulture;
            string f(double x) => x.ToString("0.#########", ci);
            return new List<string>
            {
                "SET SPM " + f(StepsPerMm), "SET VMAX " + f(VMax), "SET ACC " + f(Accel), "SET TRAVEL " + f(Travel),
                "SET HOMEV " + f(HomeV), "SET BACKOFF " + f(Backoff), "SET ENDINV " + (EndInv ? 1 : 0), "SET DIRINV " + (DirInv ? 1 : 0),
                "SET K0 " + f(K0), "SET K1 " + f(K1), "SET FMAX " + f(FMax), "SET BTDROP " + f(BtDropPct / 100.0), "SET BTMIN " + f(BtMin),
                "SET DWELL " + DwellMs, "SET SPINMS " + SpinMs, "SET WD " + WatchdogMs, "SET DR " + AdcRate,
                "OFFS " + Off0 + " " + Off1
            };
        }

        public void Save(string path = null)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            foreach (var fi in typeof(DrillSettings).GetFields())
            {
                var v = fi.GetValue(this);
                sb.Append(fi.Name).Append('=').Append(Convert.ToString(v, ci)).Append('\n');
            }
            try { File.WriteAllText(path ?? DefaultPath, sb.ToString()); }
            catch (Exception e) { Console.WriteLine("drill settings save: " + e.Message); }
        }

        public static DrillSettings Load(string path = null)
        {
            var s = new DrillSettings();
            path = path ?? DefaultPath;
            if (!File.Exists(path)) return s;
            var ci = CultureInfo.InvariantCulture;
            foreach (var line in File.ReadAllLines(path))
            {
                int k = line.IndexOf('=');
                if (k <= 0) continue;
                var fi = typeof(DrillSettings).GetField(line.Substring(0, k).Trim());
                if (fi == null) continue;
                try { fi.SetValue(s, Convert.ChangeType(line.Substring(k + 1).Trim(), fi.FieldType, ci)); }
                catch { }
            }
            return s;
        }
    }
}

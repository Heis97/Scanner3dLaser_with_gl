using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading.Tasks;
using System.Windows.Forms;
using FellowOakDicom;
using FellowOakDicom.Imaging;
using FellowOakDicom.Imaging.Render;
using FellowOakDicom.Imaging.Codec;
using DPointF = System.Drawing.PointF;

namespace opengl3
{
    /// <summary>
    /// Значения КТ в HU (без окна) в прямоугольной области срезов: для окна «кость» в виде вдоль цели.
    /// В orig_model кость обрезана окном КТ (обычно 30/400) и выглядит сплошной белой.
    /// </summary>
    public class CtHuRegion
    {
        public int x0, y0, z0, nx, ny, nz;
        public short[] hu;

        /// <summary>срезы z0..z1 (номера исходных срезов по порядку SlicesAxial), пиксели x0..x1, y0..y1 включительно</summary>
        public static CtHuRegion Build(CtSliceFull ct, int x0, int x1, int y0, int y1, int z0, int z1, out string err)
        {
            err = null;
            if (ct?.SlicesAxial == null || ct.SlicesAxial.Count == 0) { err = "нет исходных срезов DICOM"; return null; }
            var r = new CtHuRegion { x0 = x0, y0 = y0, z0 = z0, nx = x1 - x0 + 1, ny = y1 - y0 + 1, nz = z1 - z0 + 1 };
            if (r.nx <= 0 || r.ny <= 0 || r.nz <= 0) { err = "пустая область"; return null; }
            r.hu = new short[(long)r.nx * r.ny * r.nz];
            string first_err = null;
            Parallel.For(0, r.nz, k =>
            {
                try
                {
                    var ds = ct.SlicesAxial[z0 + k].Dataset;
                    if (ds.InternalTransferSyntax.IsEncapsulated) ds = ds.Clone(DicomTransferSyntax.ExplicitVRLittleEndian);
                    double slope = ds.GetSingleValueOrDefault(DicomTag.RescaleSlope, 1.0);
                    double icpt = ds.GetSingleValueOrDefault(DicomTag.RescaleIntercept, 0.0);
                    var px = PixelDataFactory.Create(DicomPixelData.Create(ds), 0);
                    int w = px.Width, h = px.Height;
                    long off = (long)k * r.nx * r.ny;
                    for (int y = 0; y < r.ny; y++)
                    {
                        int yy = y0 + y;
                        for (int x = 0; x < r.nx; x++)
                        {
                            int xx = x0 + x;
                            double v = (xx >= 0 && yy >= 0 && xx < w && yy < h) ? px.GetPixel(xx, yy) * slope + icpt : -1000;
                            r.hu[off + y * r.nx + x] = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(v)));
                        }
                    }
                }
                catch (Exception ex) { if (first_err == null) first_err = ex.Message; }
            });
            if (first_err != null) { err = "не прочитать пиксели DICOM: " + first_err; return null; }
            return r;
        }

        public bool Covers(int ax0, int ax1, int ay0, int ay1, int az0, int az1)
        {
            return ax0 >= x0 && ay0 >= y0 && az0 >= z0 && ax1 < x0 + nx && ay1 < y0 + ny && az1 < z0 + nz;
        }

        /// <summary>трилинейная выборка: x, y - пиксели среза, zr - номер исходного среза (дробный); вне области - -1000</summary>
        public double Sample(double x, double y, double zr)
        {
            double fx = x - x0, fy = y - y0, fz = zr - z0;
            int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy), iz = (int)Math.Floor(fz);
            if (ix < 0 || iy < 0 || iz < 0 || ix >= nx - 1 || iy >= ny - 1 || iz >= nz - 1) return -1000;
            double ax = fx - ix, ay = fy - iy, az = fz - iz;
            long sxy = (long)nx * ny;
            long i0 = iz * sxy + iy * nx + ix;
            double c00 = hu[i0] * (1 - ax) + hu[i0 + 1] * ax;
            double c10 = hu[i0 + nx] * (1 - ax) + hu[i0 + nx + 1] * ax;
            double c01 = hu[i0 + sxy] * (1 - ax) + hu[i0 + sxy + 1] * ax;
            double c11 = hu[i0 + sxy + nx] * (1 - ax) + hu[i0 + sxy + nx + 1] * ax;
            double c0 = c00 * (1 - ay) + c10 * ay, c1 = c01 * (1 - ay) + c11 * ay;
            return c0 * (1 - az) + c1 * az;
        }
    }

    /// <summary>
    /// Вид вдоль выбранной цели: три среза через её ось.
    ///   A - плоскость, содержащая ось цели (поворот вокруг оси задаётся ползунком; при 0 - ближе всего к аксиальной);
    ///   B - тоже вдоль оси, перпендикулярно A;
    ///   C - поперёк оси на заданной глубине (сечение ножки и винта).
    /// Вход сверху, глубина растёт вниз. В A и B ручки входа (круг) и конца (квадрат) можно тянуть мышью;
    /// колесо: в A и B - поворот плоскости, в C - глубина среза.
    /// </summary>
    public class TargetViewForm : Form
    {
        readonly NavigSys ns;
        NavigTarget target;
        /// <summary>PictureBox, который принимает фокус: иначе до него не доходит колесо мыши</summary>
        class FocusPictureBox : PictureBox
        {
            public FocusPictureBox() { SetStyle(ControlStyles.Selectable, true); TabStop = true; }
        }
        readonly PictureBox[] boxes = new PictureBox[3];
        TrackBar tr_rot, tr_depth;
        NumericUpDown num_fov, num_w, num_l;
        CheckBox chk_hu;
        Label lbl_title, lbl_rot, lbl_depth, lbl_status;
        CtHuRegion hu;
        string hu_error;

        struct ViewGeom { public Point3d_GL c, h, v; public double mpp; public int W, H; }
        readonly ViewGeom[] geom = new ViewGeom[3];
        readonly Bitmap[] ct_bmp = new Bitmap[3];
        double depth_mm = 10;

        int drag_view = -1, drag_handle = 0;
        DPointF drag_prev;

        static readonly Color colA = Color.FromArgb(255, 160, 40), colB = Color.FromArgb(60, 200, 255), colC = Color.FromArgb(255, 230, 60);

        /// <summary>цель изменена ручками в этом окне (основная форма обновляет срезы, 3d и таблицу свойств)</summary>
        public event Action<NavigTarget> TargetEdited;

        public TargetViewForm(NavigSys ns)
        {
            this.ns = ns;
            Text = "Вид вдоль цели";
            Size = new Size(1300, 560);
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;

            // высота панели - по содержимому (при крупном масштабе экрана строки переносятся)
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Padding = new Padding(4) };
            lbl_title = new Label { AutoSize = false, Width = 260, Height = 24, Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
            top.Controls.Add(lbl_title);
            top.Controls.Add(new Label { Text = "Поворот A/B вокруг оси", AutoSize = false, Width = 150, Height = 24, TextAlign = ContentAlignment.MiddleRight });
            tr_rot = new TrackBar { Minimum = -90, Maximum = 90, TickFrequency = 15, SmallChange = 5, LargeChange = 15, Width = 180, Height = 24, AutoSize = false };
            tr_rot.ValueChanged += (s, e) => UpdateAll();
            top.Controls.Add(tr_rot);
            lbl_rot = new Label { AutoSize = false, Width = 50, Height = 24, TextAlign = ContentAlignment.MiddleLeft };
            top.Controls.Add(lbl_rot);
            top.Controls.Add(new Label { Text = "Глубина среза C", AutoSize = false, Width = 110, Height = 24, TextAlign = ContentAlignment.MiddleRight });
            tr_depth = new TrackBar { Minimum = -80, Maximum = 80, TickFrequency = 10, SmallChange = 1, LargeChange = 10, Width = 220, Height = 24, AutoSize = false };
            tr_depth.ValueChanged += (s, e) => { if (updating) return; depth_mm = tr_depth.Value * 0.5; UpdateAll(); };
            top.Controls.Add(tr_depth);
            lbl_depth = new Label { AutoSize = false, Width = 70, Height = 24, TextAlign = ContentAlignment.MiddleLeft };
            top.Controls.Add(lbl_depth);
            top.Controls.Add(new Label { Text = "Поле, мм", AutoSize = false, Width = 60, Height = 24, TextAlign = ContentAlignment.MiddleRight });
            num_fov = new NumericUpDown { Minimum = 20, Maximum = 250, Value = 60, Increment = 10, Width = 60 };
            num_fov.ValueChanged += (s, e) => UpdateAll();
            top.Controls.Add(num_fov);
            chk_hu = new CheckBox { Text = "Окно по HU: W", Checked = true, AutoSize = true, Margin = new Padding(12, 5, 0, 0) };
            chk_hu.CheckedChanged += (s, e) => UpdateAll();
            top.Controls.Add(chk_hu);
            num_w = new NumericUpDown { Minimum = 100, Maximum = 5000, Value = 1800, Increment = 100, Width = 65 };
            num_w.ValueChanged += (s, e) => UpdateAll();
            top.Controls.Add(num_w);
            top.Controls.Add(new Label { Text = "L", AutoSize = false, Width = 16, Height = 24, TextAlign = ContentAlignment.MiddleRight });
            num_l = new NumericUpDown { Minimum = -1000, Maximum = 3000, Value = 400, Increment = 50, Width = 65 };
            num_l.ValueChanged += (s, e) => UpdateAll();
            top.Controls.Add(num_l);
            lbl_status = new Label { AutoSize = false, Width = 700, Height = 22, ForeColor = Color.DimGray, TextAlign = ContentAlignment.MiddleLeft };
            top.Controls.Add(lbl_status);

            table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Color.Black };
            for (int i = 0; i < 3; i++) table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            for (int k = 0; k < 3; k++)
            {
                int kk = k;
                // картинка рисуется под размер окна; StretchImage - на случай, если размер успел смениться
                var pb = new FocusPictureBox { Dock = DockStyle.Fill, BackColor = Color.Black, Margin = new Padding(1), SizeMode = PictureBoxSizeMode.StretchImage };
                pb.Resize += (s, e) => { resize_timer.Stop(); resize_timer.Start(); };
                pb.MouseEnter += (s, e) => pb.Focus();
                pb.MouseWheel += (s, e) => OnWheel(kk, e.Delta);
                pb.MouseDown += (s, e) => OnMouseDown(kk, e);
                pb.MouseMove += (s, e) => OnMouseMove(kk, e);
                pb.MouseUp += (s, e) => OnMouseUp(kk, e);
                boxes[k] = pb;
                table.Controls.Add(pb, k, 0);
            }
            Controls.Add(table);
            Controls.Add(top);
            Shown += (s, e) => UpdateAll();
            ResizeEnd += (s, e) => UpdateAll();
            UpdateRanges();
        }

        TableLayoutPanel table;
        /// <summary>перерисовка после изменения размеров - когда раскладка окна устоялась</summary>
        readonly Timer resize_timer = CreateResizeTimer();
        static Timer CreateResizeTimer() { return new Timer { Interval = 150 }; }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            resize_timer.Tick += (s, ev) => { resize_timer.Stop(); UpdateAll(); };
        }

        /// <summary>точка курсора в пикселях картинки вида k (картинка растянута на окно)</summary>
        DPointF ToBmp(int k, MouseEventArgs e)
        {
            var cs = boxes[k].ClientSize;
            float sx = cs.Width > 0 ? geom[k].W / (float)cs.Width : 1, sy = cs.Height > 0 ? geom[k].H / (float)cs.Height : 1;
            return new DPointF(e.X * sx, e.Y * sy);
        }

        /// <summary>показать другую цель (null - пусто)</summary>
        public void SetTarget(NavigTarget t)
        {
            if (t != target)
            {
                target = t;
                // глубина по умолчанию - треть длины цели: обычно там перешеек ножки
                if (t != null) depth_mm = Math.Round(t.l / 3 * 2) / 2;
            }
            UpdateRanges();
            UpdateAll();
        }

        void UpdateRanges()
        {
            double L = target != null ? target.l : 40;
            double ap = ns?.model != null ? ns.model.target_approach_mm : 40;
            int mn = (int)Math.Floor(-ap * 2), mx = (int)Math.Ceiling((L + 10) * 2);
            double keep = depth_mm;
            updating = true;
            try
            {
                tr_depth.Minimum = Math.Min(mn, mx - 1);
                tr_depth.Maximum = mx;
                int v = (int)Math.Round(keep * 2);
                tr_depth.Value = Math.Max(tr_depth.Minimum, Math.Min(tr_depth.Maximum, v));
            }
            finally { updating = false; }
            depth_mm = tr_depth.Value * 0.5;
        }
        bool updating = false;

        // ---------- геометрия ----------
        static double Dot(Point3d_GL a, Point3d_GL b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
        static Point3d_GL Cross(Point3d_GL a, Point3d_GL b) { return new Point3d_GL(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x); }
        static Point3d_GL Unit(Point3d_GL a) { double n = Math.Sqrt(Dot(a, a)); return n > 1e-12 ? a / n : a; }

        /// <summary>ось цели w и оси плоскостей A (a) и B (b) с учётом поворота</summary>
        bool Basis(out Point3d_GL w, out Point3d_GL a, out Point3d_GL b)
        {
            w = a = b = new Point3d_GL();
            if (target == null) return false;
            var d = target.p2 - target.p1;
            double L = Math.Sqrt(Dot(d, d));
            if (L < 1e-6) return false;
            w = d / L;
            // A при нулевом повороте содержит ось цели и направление, перпендикулярное оси Z модели (поперёк срезов КТ)
            var zr = Math.Abs(w.z) > 0.95 ? new Point3d_GL(1, 0, 0) : new Point3d_GL(0, 0, 1);
            var a0 = Unit(Cross(w, zr));
            var b0 = Unit(Cross(a0, w));
            double phi = tr_rot.Value * Math.PI / 180, c = Math.Cos(phi), s = Math.Sin(phi);
            a = a0 * c + b0 * s;
            b = b0 * c - a0 * s;
            return true;
        }

        bool ComputeGeom(ViewGeom[] g)
        {
            if (!Basis(out var w, out var a, out var b)) return false;
            double fov = (double)num_fov.Value;
            var mid = target.p1 + w * (target.l / 2);
            for (int k = 0; k < 3; k++)
            {
                int W = boxes[k].ClientSize.Width, H = boxes[k].ClientSize.Height;
                // окно ещё не разложено - размер по таблице
                if (W < 64 || H < 64) { W = Math.Max(64, table.ClientSize.Width / 3 - 2); H = Math.Max(64, table.ClientSize.Height - 2); }
                g[k].W = W; g[k].H = H;
                g[k].mpp = fov / Math.Min(W, H);
            }
            g[0].c = mid; g[0].h = a; g[0].v = w;
            g[1].c = mid; g[1].h = b; g[1].v = w;
            g[2].c = target.p1 + w * depth_mm; g[2].h = a; g[2].v = b;
            return true;
        }

        static DPointF ToView(ViewGeom g, Point3d_GL P)
        {
            var d = P - g.c;
            return new DPointF((float)(Dot(d, g.h) / g.mpp + g.W / 2.0), (float)(Dot(d, g.v) / g.mpp + g.H / 2.0));
        }
        static Point3d_GL FromView(ViewGeom g, DPointF p)
        {
            return g.c + g.h * ((p.X - g.W / 2.0) * g.mpp) + g.v * ((p.Y - g.H / 2.0) * g.mpp);
        }

        // ---------- выборка КТ ----------
        bool EnsureHu(ViewGeom[] g)
        {
            var m = ns.model;
            var ct = m.ctSliceFull;
            if (ct?.SlicesAxial == null || ct.SlicesAxial_mat == null || ct.SlicesAxial_mat.Count == 0) { hu_error = "нет исходных срезов DICOM"; return false; }
            double koef = ct.axial_koef > 0 ? ct.axial_koef : 1;
            double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
            for (int k = 0; k < 3; k++)
                foreach (var cx in new[] { 0, g[k].W })
                    foreach (var cy in new[] { 0, g[k].H })
                    {
                        var i = m.model_to_idx(FromView(g[k], new DPointF(cx, cy)));
                        double zr = i.z / koef;
                        x0 = Math.Min(x0, i.x); x1 = Math.Max(x1, i.x);
                        y0 = Math.Min(y0, i.y); y1 = Math.Max(y1, i.y);
                        z0 = Math.Min(z0, zr); z1 = Math.Max(z1, zr);
                    }
            int W = ct.SlicesAxial_mat[0].Width, H = ct.SlicesAxial_mat[0].Height, N = ct.SlicesAxial.Count;
            int ix0 = Math.Max(0, (int)Math.Floor(x0) - 1), ix1 = Math.Min(W - 1, (int)Math.Ceiling(x1) + 1);
            int iy0 = Math.Max(0, (int)Math.Floor(y0) - 1), iy1 = Math.Min(H - 1, (int)Math.Ceiling(y1) + 1);
            int iz0 = Math.Max(0, (int)Math.Floor(z0) - 1), iz1 = Math.Min(N - 1, (int)Math.Ceiling(z1) + 1);
            if (ix0 > ix1 || iy0 > iy1 || iz0 > iz1) { hu_error = "цель вне объёма КТ"; return false; }
            if (hu != null && hu.Covers(ix0, ix1, iy0, iy1, iz0, iz1)) return true;
            // с запасом, чтобы при небольших правках не перечитывать
            int mx = (int)Math.Ceiling(20 / ct.pix_xy), mz = (int)Math.Ceiling(20 / (ct.pix_xy * koef));
            var t0 = DateTime.Now;
            var r = CtHuRegion.Build(ct, Math.Max(0, ix0 - mx), Math.Min(W - 1, ix1 + mx), Math.Max(0, iy0 - mx), Math.Min(H - 1, iy1 + mx),
                Math.Max(0, iz0 - mz), Math.Min(N - 1, iz1 + mz), out string err);
            if (r == null) { hu_error = err; return false; }
            hu = r;
            hu_error = null;
            Console.WriteLine("Вид вдоль цели: HU " + r.nx + "x" + r.ny + "x" + r.nz + " за " + Math.Round((DateTime.Now - t0).TotalMilliseconds) + " мс");
            return true;
        }

        Bitmap RenderCt(ViewGeom g, bool use_hu)
        {
            var m = ns.model;
            var ct = m.ctSliceFull;
            double koef = ct.axial_koef > 0 ? ct.axial_koef : 1;
            var i0 = m.model_to_idx(FromView(g, new DPointF(0.5f, 0.5f)));
            var dh = g.h * (g.mpp / ct.pix_xy);
            var dv = g.v * (g.mpp / ct.pix_xy);
            double lo = (double)num_l.Value - (double)num_w.Value / 2, ww = (double)num_w.Value;
            var vol = m.orig_model;
            var off = m.orig_model_offset;
            var bmp = new Bitmap(g.W, g.H, PixelFormat.Format24bppRgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, g.W, g.H), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            var row = new byte[bd.Stride * g.H];
            var hu_r = hu;
            Parallel.For(0, g.H, j =>
            {
                for (int i = 0; i < g.W; i++)
                {
                    double x = i0.x + dh.x * i + dv.x * j, y = i0.y + dh.y * i + dv.y * j, z = i0.z + dh.z * i + dv.z * j;
                    double gray;
                    if (use_hu && hu_r != null)
                        gray = (hu_r.Sample(x, y, z / koef) - lo) / ww * 255;
                    else
                        gray = SampleByte(vol, x - off[0], y - off[1], z - off[2]);
                    byte b = (byte)Math.Max(0, Math.Min(255, gray));
                    int p = j * bd.Stride + i * 3;
                    row[p] = b; row[p + 1] = b; row[p + 2] = b;
                }
            });
            System.Runtime.InteropServices.Marshal.Copy(row, 0, bd.Scan0, row.Length);
            bmp.UnlockBits(bd);
            return bmp;
        }

        static double SampleByte(byte[,,] v, double x, double y, double z)
        {
            int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y), iz = (int)Math.Floor(z);
            if (v == null || ix < 0 || iy < 0 || iz < 0 || ix >= v.GetLength(0) - 1 || iy >= v.GetLength(1) - 1 || iz >= v.GetLength(2) - 1) return 0;
            double ax = x - ix, ay = y - iy, az = z - iz;
            double c00 = v[ix, iy, iz] * (1 - ax) + v[ix + 1, iy, iz] * ax;
            double c10 = v[ix, iy + 1, iz] * (1 - ax) + v[ix + 1, iy + 1, iz] * ax;
            double c01 = v[ix, iy, iz + 1] * (1 - ax) + v[ix + 1, iy, iz + 1] * ax;
            double c11 = v[ix, iy + 1, iz + 1] * (1 - ax) + v[ix + 1, iy + 1, iz + 1] * ax;
            return (c00 * (1 - ay) + c10 * ay) * (1 - az) + (c01 * (1 - ay) + c11 * ay) * az;
        }

        // ---------- обновление ----------
        /// <summary>пересчитать срезы и нарисовать (после смены цели, её правки, поворота, глубины)</summary>
        public void UpdateAll()
        {
            if (updating || IsDisposed || boxes[2] == null || tr_rot == null || lbl_status == null) return;
            lbl_rot.Text = tr_rot.Value + "°";
            lbl_depth.Text = depth_mm.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " мм";
            if (drag_view >= 0) return;   // пока тянем ручку - срезы заморожены
            var m = ns?.model;
            if (target == null || m == null || m.ctSliceFull == null || m.orig_model == null || !ComputeGeom(geom))
            {
                lbl_title.Text = target == null ? "цель не выбрана" : target.name;
                for (int k = 0; k < 3; k++) { boxes[k].Image?.Dispose(); boxes[k].Image = null; }
                return;
            }
            lbl_title.Text = target.name + ":  L " + target.l.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) +
                "  D " + target.d.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " мм";
            bool use_hu = chk_hu.Checked && EnsureHu(geom);
            lbl_status.Text = chk_hu.Checked && !use_hu ? "окно по HU недоступно (" + hu_error + ") - показан объём модели" :
                "A, B: тянуть ● вход / ■ конец / тело цели; колесо - поворот.  C: колесо - глубина.";
            for (int k = 0; k < 3; k++)
            {
                ct_bmp[k]?.Dispose();
                ct_bmp[k] = RenderCt(geom[k], use_hu);
            }
            Compose(geom);
        }

        /// <summary>картинки = срез КТ + разметка (при перетаскивании - только разметка на замороженных срезах)</summary>
        void Compose(ViewGeom[] g)
        {
            for (int k = 0; k < 3; k++)
            {
                if (ct_bmp[k] == null) continue;
                var bmp = new Bitmap(ct_bmp[k]);
                using (var gr = Graphics.FromImage(bmp))
                {
                    gr.SmoothingMode = SmoothingMode.AntiAlias;
                    gr.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    if (k < 2) DrawAlong(gr, g, k); else DrawCross(gr, g);
                    DrawScale(gr, g[k]);
                }
                var old = boxes[k].Image;
                boxes[k].Image = bmp;
                old?.Dispose();
            }
        }

        static Color TColor(NavigTarget t, int alpha = 255)
        {
            return Color.FromArgb(alpha, (int)Math.Max(0, Math.Min(255, 255 * t.color[0])), (int)Math.Max(0, Math.Min(255, 255 * t.color[1])), (int)Math.Max(0, Math.Min(255, 255 * t.color[2])));
        }

        static void DrawText(Graphics g, string text, float x, float y, float size, Color color)
        {
            using (var f = new Font("Segoe UI", size, FontStyle.Bold))
            using (var sh = new SolidBrush(Color.FromArgb(210, 0, 0, 0)))
            using (var br = new SolidBrush(color))
            {
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        if (dx != 0 || dy != 0) g.DrawString(text, f, sh, x + dx, y + dy);
                g.DrawString(text, f, br, x, y);
            }
        }

        static void DrawScale(Graphics g, ViewGeom v)
        {
            float len = (float)(10 / v.mpp);
            float x = 12, y = v.H - 14;
            using (var p = new Pen(Color.White, 2f))
            {
                g.DrawLine(p, x, y, x + len, y);
                g.DrawLine(p, x, y - 4, x, y + 4);
                g.DrawLine(p, x + len, y - 4, x + len, y + 4);
            }
            DrawText(g, "10 мм", x + len + 6, y - 9, 8f, Color.White);
        }

        /// <summary>виды A и B: плоскость содержит ось цели</summary>
        void DrawAlong(Graphics gr, ViewGeom[] gg, int k)
        {
            var g = gg[k];
            var t = target;
            var w = g.v;
            var n = Cross(g.h, g.v);
            // другие цели, проходящие через эту плоскость
            foreach (var o in ns.targets)
            {
                if (o == t || (o.name != null && o.name.StartsWith(NavigSys.axis_marker_prefix))) continue;
                DrawOtherInPlane(gr, g, n, o);
            }
            var col = TColor(t);
            double r = t.d / 2;
            var p1 = t.p1; var p2 = t.p2;
            var poly = new[] { ToView(g, p1 + g.h * r), ToView(g, p2 + g.h * r), ToView(g, p2 - g.h * r), ToView(g, p1 - g.h * r) };
            using (var fill = new SolidBrush(TColor(t, 60)))
            using (var pen = new Pen(col, 1.6f))
            {
                gr.FillPolygon(fill, poly);
                gr.DrawPolygon(pen, poly);
            }
            var a = ToView(g, p1); var b = ToView(g, p2);
            var ap = ToView(g, p1 - w * ns.model.target_approach_mm);
            using (var pa = new Pen(TColor(t, 200), 1.2f) { DashStyle = DashStyle.Dash }) gr.DrawLine(pa, ap, a);
            using (var px = new Pen(TColor(t, 230), 1f) { DashStyle = DashStyle.Dot }) gr.DrawLine(px, a, b);
            // метки глубины каждые 5 мм, подписи каждые 10
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            using (var pt = new Pen(Color.White, 1f))
                for (double s = 5; s < t.l - 0.5; s += 5)
                {
                    var q = ToView(g, p1 + w * s + g.h * (r + 1));
                    float tl = Math.Abs(s % 10) < 1e-6 ? 9 : 5;
                    gr.DrawLine(pt, q.X, q.Y, q.X + tl, q.Y);
                    if (Math.Abs(s % 10) < 1e-6) DrawText(gr, s.ToString("0", ci), q.X + tl + 2, q.Y - 8, 7.5f, Color.White);
                }
            // где срез C
            var cpt = ToView(g, p1 + w * depth_mm);
            using (var pc = new Pen(colC, 1.2f) { DashStyle = DashStyle.Dash }) gr.DrawLine(pc, 0, cpt.Y, g.W, cpt.Y);
            DrawText(gr, "C " + depth_mm.ToString("0.0", ci), 4, cpt.Y - 17, 8f, colC);
            // ручки
            using (var wb = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
            using (var ph = new Pen(col, 2f))
            {
                gr.FillEllipse(wb, a.X - 6, a.Y - 6, 12, 12); gr.DrawEllipse(ph, a.X - 6, a.Y - 6, 12, 12);
                gr.FillRectangle(wb, b.X - 5, b.Y - 5, 10, 10); gr.DrawRectangle(ph, b.X - 5, b.Y - 5, 10, 10);
            }
            DrawText(gr, k == 0 ? "A: вдоль оси, поворот " + tr_rot.Value + "°" : "B: вдоль оси, ⟂ A", 6, 6, 9f, k == 0 ? colA : colB);
            // направление второй плоскости на этом виде
            DrawText(gr, k == 0 ? "← → : след B" : "← → : след A", 6, 24, 7.5f, Color.Gainsboro);
        }

        /// <summary>часть другой цели в пределах её радиуса + 1 мм от плоскости вида</summary>
        void DrawOtherInPlane(Graphics gr, ViewGeom g, Point3d_GL n, NavigTarget o)
        {
            double d1 = Dot(o.p1 - g.c, n), d2 = Dot(o.p2 - g.c, n);
            double tol = o.d / 2 + 1;
            double s0, s1;
            if (Math.Abs(d2 - d1) < 1e-9) { if (Math.Abs(d1) > tol) return; s0 = 0; s1 = 1; }
            else
            {
                s0 = (-tol - d1) / (d2 - d1); s1 = (tol - d1) / (d2 - d1);
                if (s0 > s1) { var tmp = s0; s0 = s1; s1 = tmp; }
                s0 = Math.Max(0, s0); s1 = Math.Min(1, s1);
                if (s0 > s1) return;
            }
            var q0 = ToView(g, o.p1 + (o.p2 - o.p1) * s0);
            var q1 = ToView(g, o.p1 + (o.p2 - o.p1) * s1);
            float wpx = (float)Math.Max(2, o.d / g.mpp);
            using (var p = new Pen(TColor(o, 140), wpx) { StartCap = LineCap.Round, EndCap = LineCap.Round }) gr.DrawLine(p, q0, q1);
            DrawText(gr, o.name, (q0.X + q1.X) / 2 + wpx / 2 + 3, (q0.Y + q1.Y) / 2 - 8, 7.5f, TColor(o));
        }

        /// <summary>вид C: поперёк оси цели на глубине depth_mm</summary>
        void DrawCross(Graphics gr, ViewGeom[] gg)
        {
            var g = gg[2];
            var t = target;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var n = Cross(g.h, g.v);
            // следы плоскостей A (по горизонтали) и B (по вертикали)
            using (var pa = new Pen(Color.FromArgb(150, colA), 1f) { DashStyle = DashStyle.Dash }) gr.DrawLine(pa, 0, g.H / 2f, g.W, g.H / 2f);
            using (var pb = new Pen(Color.FromArgb(150, colB), 1f) { DashStyle = DashStyle.Dash }) gr.DrawLine(pb, g.W / 2f, 0, g.W / 2f, g.H);
            // другие цели, пересекающие плоскость C
            foreach (var o in ns.targets)
            {
                if (o == t || (o.name != null && o.name.StartsWith(NavigSys.axis_marker_prefix))) continue;
                double d1 = Dot(o.p1 - g.c, n), d2 = Dot(o.p2 - g.c, n);
                if (Math.Abs(d2 - d1) < 1e-9 || d1 * d2 > 0) continue;
                var q = ToView(g, o.p1 + (o.p2 - o.p1) * (-d1 / (d2 - d1)));
                float ro = (float)(o.d / 2 / g.mpp);
                using (var p = new Pen(TColor(o, 200), 1.5f)) gr.DrawEllipse(p, q.X - ro, q.Y - ro, 2 * ro, 2 * ro);
                DrawText(gr, o.name, q.X + ro + 3, q.Y - 8, 7.5f, TColor(o));
            }
            float r = (float)(t.d / 2 / g.mpp);
            bool inside = depth_mm >= 0 && depth_mm <= t.l;
            var c = new DPointF(g.W / 2f, g.H / 2f);
            using (var fill = new SolidBrush(TColor(t, inside ? 70 : 25)))
            using (var pen = new Pen(TColor(t), 2f) { DashStyle = inside ? DashStyle.Solid : DashStyle.Dash })
            {
                gr.FillEllipse(fill, c.X - r, c.Y - r, 2 * r, 2 * r);
                gr.DrawEllipse(pen, c.X - r, c.Y - r, 2 * r, 2 * r);
            }
            using (var pr = new Pen(Color.Red, 1.5f))
            {
                gr.DrawLine(pr, c.X - 4, c.Y, c.X + 4, c.Y);
                gr.DrawLine(pr, c.X, c.Y - 4, c.X, c.Y + 4);
            }
            DrawText(gr, "C: поперёк оси, глубина " + depth_mm.ToString("0.0", ci) + " мм" + (inside ? "" : (depth_mm < 0 ? " (до входа)" : " (за концом)")), 6, 6, 9f, colC);
            DrawText(gr, "— след A", 6, 24, 7.5f, colA);
            DrawText(gr, "| след B", 80, 24, 7.5f, colB);
        }

        // ---------- мышь ----------
        void OnWheel(int k, int delta)
        {
            int st = delta > 0 ? 1 : -1;
            if (k == 2) tr_depth.Value = Math.Max(tr_depth.Minimum, Math.Min(tr_depth.Maximum, tr_depth.Value + st * 2));
            else tr_rot.Value = Math.Max(tr_rot.Minimum, Math.Min(tr_rot.Maximum, tr_rot.Value + st * 5));
        }

        int Hit(int k, DPointF p)
        {
            if (target == null || k > 1 || ct_bmp[k] == null) return 0;
            var g = geom[k];
            var a = ToView(g, target.p1); var b = ToView(g, target.p2);
            double da = Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            double db = Math.Sqrt((p.X - b.X) * (p.X - b.X) + (p.Y - b.Y) * (p.Y - b.Y));
            if (da <= 9 && da <= db) return NavigModel.handle_entry;
            if (db <= 9) return NavigModel.handle_tip;
            double ex = b.X - a.X, ey = b.Y - a.Y, l2 = ex * ex + ey * ey;
            if (l2 > 1e-6)
            {
                double s = ((p.X - a.X) * ex + (p.Y - a.Y) * ey) / l2;
                if (s > 0 && s < 1)
                {
                    double qx = a.X + s * ex - p.X, qy = a.Y + s * ey - p.Y;
                    if (Math.Sqrt(qx * qx + qy * qy) <= Math.Max(7, target.d / 2 / g.mpp)) return NavigModel.handle_body;
                }
            }
            return 0;
        }

        void OnMouseDown(int k, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            var p = ToBmp(k, e);
            int h = Hit(k, p);
            if (h == 0) return;
            drag_view = k; drag_handle = h; drag_prev = p;
        }

        void OnMouseMove(int k, MouseEventArgs e)
        {
            var p = ToBmp(k, e);
            if (drag_view < 0)
            {
                boxes[k].Cursor = Hit(k, p) != 0 ? Cursors.Hand : Cursors.Default;
                return;
            }
            if (k != drag_view) return;
            // плоскость заморожена на время перетаскивания: ручка двигается ровно в ней
            var g = geom[k];
            var P = FromView(g, p);
            if (drag_handle == NavigModel.handle_entry) target.set_entry_keep_tip(P);
            else if (drag_handle == NavigModel.handle_tip) target.set_tip(P);
            else
            {
                var d = P - FromView(g, drag_prev);
                target.X = target.x + d.x; target.Y = target.y + d.y; target.Z = target.z + d.z;
            }
            drag_prev = p;
            Compose(geom);
            TargetEdited?.Invoke(target);
        }

        void OnMouseUp(int k, MouseEventArgs e)
        {
            if (drag_view < 0) return;
            drag_view = -1; drag_handle = 0;
            UpdateRanges();
            UpdateAll();
            TargetEdited?.Invoke(target);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            for (int k = 0; k < 3; k++) { ct_bmp[k]?.Dispose(); boxes[k].Image?.Dispose(); }
            hu = null;
            resize_timer.Dispose();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Emgu.CV.CvEnum;
using Emgu.CV.Structure;
using Emgu.CV.Util;
using Emgu.CV;
using Emgu.CV.Aruco;
using System.Drawing;
using System.ComponentModel;
using System.Drawing.Design;
using OpenGL;
using System.Text.Json;
using System.Windows.Forms;
using Dicom.Printing;
using CommunityToolkit.HighPerformance;
using Emgu.CV.Dnn;

namespace opengl3
{

    public class NavigModel
    {
        public CtSliceFull ctSliceFull;
        public Point3d_GL[] registr_ps;
        public int ind_ct_image = 0;
        public int ind_ct_image_sagit = 0;
        public int ind_ct_image_coronal = 0;
        double main_frame_len = 100;
        Point3d_GL transf_work_mri;

        public Mat[] ct_projections = new Mat[3];
        public int ct_bin_lvl = 255;
        public int ct_gauss_size = 1;
        public VoxelToStlGpu voxel_model;
        public string generate_model_name = "generate_model";
        public byte[,,] orig_model;
        public System.Drawing.Point[] limits_ps = new System.Drawing.Point[3];

        public bool vision_navig_axis = true;
        public bool vision_navig_work_area = true;
        public bool vision_navig_bin_area = false;
        public bool vision_navig_ct_start_frame = false;
        public bool vision_navig_target_traj = true;
        public bool vision_navig_instr = true;
        public NavigModel(string path)
        {
            ctSliceFull = DicomSorter.LoadAndSortSlices(path);
        }
        bool update_model = false;
        public Matrix<double> ct_model_matrix = UtilMatr.eye_matr(4);
        /// <summary>
        /// координаты пациента DICOM (LPS, мм - как в просмотрщике КТ) -> система модели.
        /// Модель = индекс вокселя * pix_xy - transf_work_mri (и с обрезкой, и без); по z воксели после передискретизации
        /// до шага пикселя, поэтому индекс * pix_xy по z - расстояние от первого среза вдоль нормали к срезам.
        /// false - нет срезов с геометрией DICOM или модель ещё не построена (generate_mesh).
        /// </summary>
        public bool patient_to_model(Point3d_GL P, out Point3d_GL m)
        {
            m = new Point3d_GL();
            double[] o, r, c, n;
            if (!dicom_axes(out o, out r, out c, out n)) return false;
            double dx = P.x - o[0], dy = P.y - o[1], dz = P.z - o[2];
            var idx_mm = new Point3d_GL(dx * r[0] + dy * r[1] + dz * r[2], dx * c[0] + dy * c[1] + dz * c[2], dx * n[0] + dy * n[1] + dz * n[2]);
            m = idx_mm - transf_work_mri;
            return true;
        }

        /// <summary>система модели -> координаты пациента DICOM (LPS, мм)</summary>
        public bool model_to_patient(Point3d_GL p, out Point3d_GL P)
        {
            P = new Point3d_GL();
            double[] o, r, c, n;
            if (!dicom_axes(out o, out r, out c, out n)) return false;
            var q = p + transf_work_mri;
            P = new Point3d_GL(o[0] + q.x * r[0] + q.y * c[0] + q.z * n[0],
                               o[1] + q.x * r[1] + q.y * c[1] + q.z * n[1],
                               o[2] + q.x * r[2] + q.y * c[2] + q.z * n[2]);
            return true;
        }

        /// <summary>начало (центр первого вокселя первого среза) и оси объёма в координатах пациента</summary>
        bool dicom_axes(out double[] o, out double[] r, out double[] c, out double[] n)
        {
            o = r = c = n = null;
            if (orig_model == null || ctSliceFull == null || ctSliceFull.SlicesAxial == null || ctSliceFull.SlicesAxial.Count == 0) return false;
            var s0 = ctSliceFull.SlicesAxial[0];
            if (s0.ImagePositionPatient == null || s0.ImageOrientationPatient == null
                || s0.ImagePositionPatient.Length < 3 || s0.ImageOrientationPatient.Length < 6) return false;
            o = s0.ImagePositionPatient;
            r = new[] { s0.ImageOrientationPatient[0], s0.ImageOrientationPatient[1], s0.ImageOrientationPatient[2] };
            c = new[] { s0.ImageOrientationPatient[3], s0.ImageOrientationPatient[4], s0.ImageOrientationPatient[5] };
            n = new[] { r[1] * c[2] - r[2] * c[1], r[2] * c[0] - r[0] * c[2], r[0] * c[1] - r[1] * c[0] };
            return true;
        }

        public void generate_mesh(bool limits)
        {
            //gen_voxel_model=============================================================
            // срезы передискретизируются по z до шага пикселя: дальше все расчёты считают воксель кубическим (pix_xy)
            if (limits) orig_model = DicomProcess.compVoxelModel(ctSliceFull.SlicesAxial_mat, limits_ps, ctSliceFull.axial_koef);
            else orig_model = DicomProcess.compVoxelModel(ctSliceFull.SlicesAxial_mat, ctSliceFull.axial_koef);
            if (orig_model == null) return;
            // индекс вокселя orig_model = полный индекс объёма (model_to_idx) - orig_model_offset
            orig_model_offset = limits ? new[] { limits_ps[0].X, limits_ps[1].X, limits_ps[2].X } : new[] { 0, 0, 0 };


            //========================================================================
            ct_model_matrix = UtilMatr.matrix_cv(new Point3d_GL(), new Point3d_GL());
            if (limits)
            {
                var p_trans = new Point3d_GL(ctSliceFull.pix_xy * (limits_ps[0].Y - limits_ps[0].X) / 2, ctSliceFull.pix_xy * (limits_ps[1].Y - limits_ps[1].X) / 2, ctSliceFull.pix_xy * (limits_ps[2].Y - limits_ps[2].X) / 2);
                var matr_cent = UtilMatr.to_matrix(UtilMatr.matrix_cv(-p_trans, new Point3d_GL(0, 0, 0)));
                transf_work_mri = p_trans + new Point3d_GL(limits_ps[0].X * ctSliceFull.pix_xy, limits_ps[1].X * ctSliceFull.pix_xy, limits_ps[2].X * ctSliceFull.pix_xy);
                ct_model_matrix = UtilMatr.matrix_cv(-p_trans, new Point3d_GL());
                M_self = ct_model_matrix;
            }
            else
            {
                transf_work_mri = new Point3d_GL(orig_model.GetLength(0) * ctSliceFull.pix_xy / 2, orig_model.GetLength(1) * ctSliceFull.pix_xy / 2, orig_model.GetLength(2) * ctSliceFull.pix_xy / 2);

                ct_model_matrix = UtilMatr.matrix_cv(-transf_work_mri, new Point3d_GL());
                M_self = ct_model_matrix;
            }

            //if registr in abs_model

            registr_ps = Point3d_GL.multMatr(registr_ps, M_self);

            update_model = true;
            //var reg_ps = GL1.addPointMesh(navig_system.model.ctSliceFull.registr_ps, Color3d_GL.red(), "reg_ps");
            //add_navig_scene_obj_ct(reg_ps, NavigVision);
            // set_matr_store_navig_scene_objs_ct(NavigMatrixType.CtToModel, UtilMatr.to_matrix(ct_model_matrix),NavigVision);  
        }
        // ================= цели на срезах КТ: отображение и правка мышью =================
        /// <summary>выбранная цель: рисуется целиком, с ручками входа и конца</summary>
        public NavigTarget selected_target;
        /// <summary>false - остальные цели показываются только там, где они пересекают текущий срез; true - все целиком</summary>
        public bool targets_show_all = false;
        /// <summary>запас к радиусу цели, в пределах которого цель считается лежащей в срезе, мм</summary>
        public double target_slice_tol_mm = 1.0;
        /// <summary>длина пунктира продолжения траектории наружу от входа (путь инструмента), мм</summary>
        public double target_approach_mm = 40;

        public const int handle_none = 0, handle_entry = 1, handle_tip = 2, handle_body = 3;

        /// <summary>начало orig_model в полном изотропном объёме (при построении с обрезкой), вокселей</summary>
        public int[] orig_model_offset = new[] { 0, 0, 0 };

        /// <summary>
        /// точка модели -> индексы полного изотропного объёма (x, y, z) в вокселях: x, y - пиксели среза, z - номер среза * axial_koef.
        /// Индекс в orig_model = этот индекс - orig_model_offset.
        /// </summary>
        public Point3d_GL model_to_idx(Point3d_GL p)
        {
            return (p + transf_work_mri) / ctSliceFull.pix_xy;
        }
        public Point3d_GL idx_to_model(Point3d_GL i)
        {
            return i * ctSliceFull.pix_xy - transf_work_mri;
        }

        /// <summary>
        /// точка на картинке среза (как её видит пользователь) для индексов объёма.
        /// ax: 2 - аксиальный (x, y), 0 - сагиттальный (z, y), 1 - фронтальный (x, z: картинка повёрнута и отражена)
        /// </summary>
        static PointF idx_to_view(int ax, Point3d_GL i)
        {
            if (ax == 2) return new PointF((float)i.x, (float)i.y);
            if (ax == 0) return new PointF((float)i.z, (float)i.y);
            return new PointF((float)i.x, (float)i.z);
        }
        /// <summary>то же в координатах Mat до поворота (фронтальный срез рисуется до Rotate/Flip)</summary>
        static PointF idx_to_mat(int ax, Point3d_GL i)
        {
            if (ax == 1) return new PointF((float)i.z, (float)i.x);
            return idx_to_view(ax, i);
        }
        /// <summary>координата вдоль нормали к срезу, вокселей</summary>
        static double idx_depth(int ax, Point3d_GL i)
        {
            return ax == 2 ? i.z : (ax == 0 ? i.x : i.y);
        }
        /// <summary>точка картинки + глубина -> индексы объёма</summary>
        static Point3d_GL view_to_idx(int ax, PointF v, double depth)
        {
            if (ax == 2) return new Point3d_GL(v.X, v.Y, depth);
            if (ax == 0) return new Point3d_GL(depth, v.Y, v.X);
            return new Point3d_GL(v.X, depth, v.Y);
        }
        /// <summary>положение текущего среза вдоль его нормали, вокселей изотропного объёма</summary>
        double slice_depth(int ax)
        {
            if (ax == 2) return ind_ct_image * ctSliceFull.axial_koef;
            if (ax == 0) return ind_ct_image_sagit;
            return ind_ct_image_coronal;
        }

        public Mat draw_navig_targets(Mat mat, List<NavigTarget> targets, int ax = 0)//ax = 0, 1 ,2 -> x,y,z
        {
            foreach (var t in targets)
            {
                if (t == selected_target) continue;
                if (t.name != null && t.name.StartsWith(NavigSys.axis_marker_prefix) && !targets_show_all) continue;
                if (targets_show_all) draw_target_projection(mat, t, ax, false);
                else draw_target_cut(mat, t, ax);
            }
            if (selected_target != null && targets.Contains(selected_target))
                draw_target_projection(mat, selected_target, ax, true);
            return mat;
        }

        public Mat draw_navig_target(Mat mat, NavigTarget target, int ax = 0)
        {
            return draw_target_projection(mat, target, ax, false);
        }

        static MCvScalar target_bgr(NavigTarget t, double k = 1)
        {
            return new MCvScalar(255 * t.color[2] * k, 255 * t.color[1] * k, 255 * t.color[0] * k);
        }
        static Point rnd(PointF p) { return new Point((int)Math.Round(p.X), (int)Math.Round(p.Y)); }

        /// <summary>проекция цели на срез: контур цилиндра диаметром D; у выбранной - ручки и путь инструмента</summary>
        Mat draw_target_projection(Mat mat, NavigTarget t, int ax, bool selected)
        {
            var i1 = model_to_idx(t.p1);
            var i2 = model_to_idx(t.p2);
            var a = idx_to_mat(ax, i1);
            var b = idx_to_mat(ax, i2);
            var col = target_bgr(t);
            double r = Math.Max(1, t.d / 2 / ctSliceFull.pix_xy);
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
            int th = selected ? 2 : 1;
            if (len < 1)
            {
                CvInvoke.Circle(mat, rnd(a), (int)Math.Round(r), col, th, LineType.AntiAlias);
            }
            else
            {
                double nx = -dy / len * r, ny = dx / len * r;
                var poly = new[] {
                    new Point((int)Math.Round(a.X + nx), (int)Math.Round(a.Y + ny)), new Point((int)Math.Round(b.X + nx), (int)Math.Round(b.Y + ny)),
                    new Point((int)Math.Round(b.X - nx), (int)Math.Round(b.Y - ny)), new Point((int)Math.Round(a.X - nx), (int)Math.Round(a.Y - ny)) };
                using (var vp = new VectorOfPoint(poly)) CvInvoke.Polylines(mat, vp, true, col, th, LineType.AntiAlias);
            }
            if (!selected) return mat;

            // путь инструмента: пунктир наружу от входа
            var dir3 = t.p2 - t.p1;
            double l3 = dir3.magnitude();
            if (l3 > 1e-6)
            {
                var u = dir3 / l3;
                for (double s = 0; s < target_approach_mm; s += 6)
                {
                    var q1 = idx_to_mat(ax, model_to_idx(t.p1 - u * s));
                    var q2 = idx_to_mat(ax, model_to_idx(t.p1 - u * Math.Min(s + 3, target_approach_mm)));
                    CvInvoke.Line(mat, rnd(q1), rnd(q2), col, 1, LineType.AntiAlias);
                }
            }
            // ось и ручки: вход - круг, конец - квадрат
            CvInvoke.Line(mat, rnd(a), rnd(b), col, 1, LineType.AntiAlias);
            CvInvoke.Circle(mat, rnd(a), 5, new MCvScalar(255, 255, 255), -1, LineType.AntiAlias);
            CvInvoke.Circle(mat, rnd(a), 5, col, 2, LineType.AntiAlias);
            var bp = rnd(b);
            CvInvoke.Rectangle(mat, new Rectangle(bp.X - 4, bp.Y - 4, 9, 9), new MCvScalar(255, 255, 255), -1);
            CvInvoke.Rectangle(mat, new Rectangle(bp.X - 4, bp.Y - 4, 9, 9), col, 2);
            // где ось пересекает текущий срез
            double d1 = idx_depth(ax, i1), d2 = idx_depth(ax, i2), dc = slice_depth(ax);
            if (Math.Abs(d2 - d1) > 1e-6)
            {
                double s = (dc - d1) / (d2 - d1);
                if (s >= 0 && s <= 1)
                {
                    var c = new PointF(a.X + (float)s * (b.X - a.X), a.Y + (float)s * (b.Y - a.Y));
                    CvInvoke.Circle(mat, rnd(c), 3, new MCvScalar(0, 0, 255), -1, LineType.AntiAlias);
                }
            }
            return mat;
        }

        /// <summary>часть цели, лежащая в текущем срезе (в пределах радиуса + допуск): тонкая линия; вне среза цель не видна</summary>
        Mat draw_target_cut(Mat mat, NavigTarget t, int ax)
        {
            var i1 = model_to_idx(t.p1);
            var i2 = model_to_idx(t.p2);
            double d1 = idx_depth(ax, i1), d2 = idx_depth(ax, i2), dc = slice_depth(ax);
            double tol = (t.d / 2 + target_slice_tol_mm) / ctSliceFull.pix_xy;
            double s0, s1;
            if (Math.Abs(d2 - d1) < 1e-6)
            {
                if (Math.Abs(d1 - dc) > tol) return mat;
                s0 = 0; s1 = 1;
            }
            else
            {
                s0 = (dc - tol - d1) / (d2 - d1);
                s1 = (dc + tol - d1) / (d2 - d1);
                if (s0 > s1) { var tmp = s0; s0 = s1; s1 = tmp; }
                s0 = Math.Max(0, s0); s1 = Math.Min(1, s1);
                if (s0 > s1) return mat;
            }
            var a = idx_to_mat(ax, i1);
            var b = idx_to_mat(ax, i2);
            var q0 = new PointF(a.X + (float)s0 * (b.X - a.X), a.Y + (float)s0 * (b.Y - a.Y));
            var q1 = new PointF(a.X + (float)s1 * (b.X - a.X), a.Y + (float)s1 * (b.Y - a.Y));
            var col = target_bgr(t, 0.8);
            int w = Math.Max(1, (int)Math.Round(t.d / ctSliceFull.pix_xy));
            CvInvoke.Line(mat, rnd(q0), rnd(q1), col, Math.Min(w, 6), LineType.AntiAlias);
            return mat;
        }

        // ================= перекрестие и цели поверх картинки, в экранных пикселях (чётко при любом увеличении) =================
        /// <summary>true - перекрестие и цели рисуются поверх ImageBox (paint_overlay), а не в картинку среза</summary>
        public bool overlay_screen = true;

        static System.Drawing.Color gdi_color(NavigTarget t, int alpha = 255)
        {
            int r = (int)Math.Max(0, Math.Min(255, 255 * t.color[0]));
            int g = (int)Math.Max(0, Math.Min(255, 255 * t.color[1]));
            int b = (int)Math.Max(0, Math.Min(255, 255 * t.color[2]));
            return System.Drawing.Color.FromArgb(alpha, r, g, b);
        }

        static void draw_label(System.Drawing.Graphics g, string text, System.Drawing.PointF p, float size, System.Drawing.Color color)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (var f = new System.Drawing.Font("Segoe UI", size, System.Drawing.FontStyle.Bold))
            using (var sh = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(200, 0, 0, 0)))
            using (var br = new System.Drawing.SolidBrush(color))
            {
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        if (dx != 0 || dy != 0) g.DrawString(text, f, sh, p.X + dx, p.Y + dy);
                g.DrawString(text, f, br, p);
            }
        }

        /// <summary>
        /// рисует перекрестие срезов и цели на Graphics ImageBox. to_screen - точка картинки среза (как её видит пользователь,
        /// центр пикселя i - координата i) в пиксели экрана; zoom - экранных пикселей на пиксель картинки
        /// </summary>
        public void paint_overlay(System.Drawing.Graphics g, int ax, Func<PointF, System.Drawing.PointF> to_screen, double zoom, List<NavigTarget> targets)
        {
            if (ctSliceFull == null || orig_model == null) return;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var clip = g.VisibleClipBounds;

            // перекрестие: линии через точку пересечения срезов, во всю ширину/высоту окна
            if (vision_navig_axis)
            {
                var c = idx_to_view(ax, new Point3d_GL(ind_ct_image_sagit, ind_ct_image_coronal, ind_ct_image * ctSliceFull.axial_koef));
                var cs = to_screen(c);
                var red = System.Drawing.Color.FromArgb(200, 255, 40, 40);
                var green = System.Drawing.Color.FromArgb(200, 40, 220, 40);
                var blue = System.Drawing.Color.FromArgb(200, 60, 120, 255);
                // аксиальный: гориз. - фронтальный срез (y), верт. - сагиттальный (x); сагиттальный: верт. - аксиальный (z), гориз. - y;
                // фронтальный: гориз. - аксиальный (z), верт. - x
                var hcol = ax == 1 ? blue : red;
                var vcol = ax == 0 ? blue : green;
                using (var ph = new System.Drawing.Pen(hcol, 1f))
                using (var pv = new System.Drawing.Pen(vcol, 1f))
                {
                    g.DrawLine(ph, clip.Left, cs.Y, clip.Right, cs.Y);
                    g.DrawLine(pv, cs.X, clip.Top, cs.X, clip.Bottom);
                }
            }

            if (targets == null || targets.Count == 0 || !vision_navig_target_traj) return;
            foreach (var t in targets)
            {
                if (t == selected_target) continue;
                if (t.name != null && t.name.StartsWith(NavigSys.axis_marker_prefix) && !targets_show_all) continue;
                if (targets_show_all) paint_target_projection(g, t, ax, to_screen, zoom, false);
                else paint_target_cut(g, t, ax, to_screen, zoom);
            }
            if (selected_target != null && targets.Contains(selected_target))
                paint_target_projection(g, selected_target, ax, to_screen, zoom, true);
        }

        void paint_target_projection(System.Drawing.Graphics g, NavigTarget t, int ax, Func<PointF, System.Drawing.PointF> to_screen, double zoom, bool selected)
        {
            var i1 = model_to_idx(t.p1);
            var i2 = model_to_idx(t.p2);
            var a = to_screen(idx_to_view(ax, i1));
            var b = to_screen(idx_to_view(ax, i2));
            var col = gdi_color(t);
            float r = (float)Math.Max(1.5, t.d / 2 / ctSliceFull.pix_xy * zoom);
            float dx = b.X - a.X, dy = b.Y - a.Y, len = (float)Math.Sqrt(dx * dx + dy * dy);
            using (var fill = new System.Drawing.SolidBrush(gdi_color(t, selected ? 70 : 40)))
            using (var pen = new System.Drawing.Pen(gdi_color(t, selected ? 255 : 170), selected ? 1.6f : 1f))
            {
                if (len < 1.5f)
                {
                    g.FillEllipse(fill, a.X - r, a.Y - r, 2 * r, 2 * r);
                    g.DrawEllipse(pen, a.X - r, a.Y - r, 2 * r, 2 * r);
                }
                else
                {
                    float nx = -dy / len * r, ny = dx / len * r;
                    var poly = new[] { new System.Drawing.PointF(a.X + nx, a.Y + ny), new System.Drawing.PointF(b.X + nx, b.Y + ny), new System.Drawing.PointF(b.X - nx, b.Y - ny), new System.Drawing.PointF(a.X - nx, a.Y - ny) };
                    g.FillPolygon(fill, poly);
                    g.DrawPolygon(pen, poly);
                }
            }
            if (!selected)
            {
                draw_label(g, t.name, new System.Drawing.PointF(a.X + 4, a.Y - 16), 7.5f, gdi_color(t));
                return;
            }

            // путь инструмента: пунктир наружу от входа
            var dir3 = t.p2 - t.p1;
            double l3 = dir3.magnitude();
            if (l3 > 1e-6)
            {
                var u = dir3 / l3;
                var q = to_screen(idx_to_view(ax, model_to_idx(t.p1 - u * target_approach_mm)));
                using (var pa = new System.Drawing.Pen(gdi_color(t, 200), 1.2f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                    g.DrawLine(pa, a, q);
            }
            // ось
            using (var pax = new System.Drawing.Pen(gdi_color(t, 230), 1f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot })
                g.DrawLine(pax, a, b);
            // где ось пересекает текущий срез: красный крестик
            double d1 = idx_depth(ax, i1), d2 = idx_depth(ax, i2), dc = slice_depth(ax);
            if (Math.Abs(d2 - d1) > 1e-6)
            {
                double s = (dc - d1) / (d2 - d1);
                if (s >= 0 && s <= 1)
                {
                    var c = new System.Drawing.PointF(a.X + (float)s * dx, a.Y + (float)s * dy);
                    using (var pr = new System.Drawing.Pen(System.Drawing.Color.Red, 1.5f))
                    {
                        g.DrawLine(pr, c.X - 4, c.Y - 4, c.X + 4, c.Y + 4);
                        g.DrawLine(pr, c.X - 4, c.Y + 4, c.X + 4, c.Y - 4);
                    }
                }
            }
            // ручки: вход - круг, конец - квадрат (постоянного экранного размера)
            using (var wb = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(230, 255, 255, 255)))
            using (var ph = new System.Drawing.Pen(col, 2f))
            {
                g.FillEllipse(wb, a.X - 6, a.Y - 6, 12, 12);
                g.DrawEllipse(ph, a.X - 6, a.Y - 6, 12, 12);
                g.FillRectangle(wb, b.X - 5, b.Y - 5, 10, 10);
                g.DrawRectangle(ph, b.X - 5, b.Y - 5, 10, 10);
            }
            // подпись: имя и длина
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            draw_label(g, t.name + "  L " + t.l.ToString("0.#", ci) + "  D " + t.d.ToString("0.#", ci), new System.Drawing.PointF(a.X + 9, a.Y - 20), 8.5f, System.Drawing.Color.White);
        }

        /// <summary>часть цели в текущем срезе (в пределах радиуса + допуск): полупрозрачная полоса толщиной D с подписью</summary>
        void paint_target_cut(System.Drawing.Graphics g, NavigTarget t, int ax, Func<PointF, System.Drawing.PointF> to_screen, double zoom)
        {
            var i1 = model_to_idx(t.p1);
            var i2 = model_to_idx(t.p2);
            double d1 = idx_depth(ax, i1), d2 = idx_depth(ax, i2), dc = slice_depth(ax);
            double tol = (t.d / 2 + target_slice_tol_mm) / ctSliceFull.pix_xy;
            double s0, s1;
            if (Math.Abs(d2 - d1) < 1e-6)
            {
                if (Math.Abs(d1 - dc) > tol) return;
                s0 = 0; s1 = 1;
            }
            else
            {
                s0 = (dc - tol - d1) / (d2 - d1);
                s1 = (dc + tol - d1) / (d2 - d1);
                if (s0 > s1) { var tmp = s0; s0 = s1; s1 = tmp; }
                s0 = Math.Max(0, s0); s1 = Math.Min(1, s1);
                if (s0 > s1) return;
            }
            var a = to_screen(idx_to_view(ax, i1));
            var b = to_screen(idx_to_view(ax, i2));
            var q0 = new System.Drawing.PointF(a.X + (float)s0 * (b.X - a.X), a.Y + (float)s0 * (b.Y - a.Y));
            var q1 = new System.Drawing.PointF(a.X + (float)s1 * (b.X - a.X), a.Y + (float)s1 * (b.Y - a.Y));
            float w = (float)Math.Max(2, t.d / ctSliceFull.pix_xy * zoom);
            using (var pen = new System.Drawing.Pen(gdi_color(t, 150), w) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                g.DrawLine(pen, q0, q1);
            using (var po = new System.Drawing.Pen(gdi_color(t, 255), 1f))
                g.DrawLine(po, q0, q1);
            draw_label(g, t.name, new System.Drawing.PointF((q0.X + q1.X) / 2 + w / 2 + 3, (q0.Y + q1.Y) / 2 - 8), 7.5f, gdi_color(t));
        }

        /// <summary>какую ручку выбранной цели задевает точка картинки v (пиксели картинки), tol - радиус захвата в пикселях картинки</summary>
        public int target_hit(int ax, PointF v, double tol)
        {
            var t = selected_target;
            if (t == null || ctSliceFull == null) return handle_none;
            var a = idx_to_view(ax, model_to_idx(t.p1));
            var b = idx_to_view(ax, model_to_idx(t.p2));
            double da = Math.Sqrt((v.X - a.X) * (v.X - a.X) + (v.Y - a.Y) * (v.Y - a.Y));
            double db = Math.Sqrt((v.X - b.X) * (v.X - b.X) + (v.Y - b.Y) * (v.Y - b.Y));
            if (da <= tol && da <= db) return handle_entry;
            if (db <= tol) return handle_tip;
            // расстояние до отрезка
            double ex = b.X - a.X, ey = b.Y - a.Y, l2 = ex * ex + ey * ey;
            if (l2 > 1e-6)
            {
                double s = ((v.X - a.X) * ex + (v.Y - a.Y) * ey) / l2;
                if (s > 0 && s < 1)
                {
                    double px = a.X + s * ex - v.X, py = a.Y + s * ey - v.Y;
                    if (Math.Sqrt(px * px + py * py) <= Math.Max(tol, selected_target.d / 2 / ctSliceFull.pix_xy)) return handle_body;
                }
            }
            return handle_none;
        }

        /// <summary>
        /// перетащить ручку выбранной цели в точку картинки v. Меняются только две координаты в плоскости среза,
        /// глубина ручки сохраняется. Вход и конец двигаются независимо (второй конец на месте), handle_body - сдвиг целиком на delta.
        /// </summary>
        public void target_drag(int ax, int handle, PointF v, PointF v_prev)
        {
            var t = selected_target;
            if (t == null || handle == handle_none) return;
            if (handle == handle_entry)
            {
                var i = model_to_idx(t.p1);
                t.set_entry_keep_tip(idx_to_model(view_to_idx(ax, v, idx_depth(ax, i))));
            }
            else if (handle == handle_tip)
            {
                var i = model_to_idx(t.p2);
                t.set_tip(idx_to_model(view_to_idx(ax, v, idx_depth(ax, i))));
            }
            else
            {
                var i = model_to_idx(t.p1);
                var a0 = idx_to_view(ax, i);
                var a1 = new PointF(a0.X + v.X - v_prev.X, a0.Y + v.Y - v_prev.Y);
                var p = idx_to_model(view_to_idx(ax, a1, idx_depth(ax, i)));
                t.X = p.x; t.Y = p.y; t.Z = p.z;
            }
        }

        /// <summary>точка модели, в которую указывает пиксель картинки на текущем срезе</summary>
        public Point3d_GL view_point_to_model(int ax, PointF v)
        {
            return idx_to_model(view_to_idx(ax, v, slice_depth(ax)));
        }

        /// <summary>поставить все три среза через точку модели (номера срезов: аксиальный - исходный, остальные - изотропные)</summary>
        public void goto_model_point(Point3d_GL p)
        {
            if (ctSliceFull == null || orig_model == null) return;
            var i = model_to_idx(p);
            int nAx = ctSliceFull.SlicesAxial_mat.Count, nSag = ctSliceFull.SlicesSagital.Count, nCor = ctSliceFull.SlicesCoronal.Count;
            double koef = ctSliceFull.axial_koef > 0 ? ctSliceFull.axial_koef : 1;
            ind_ct_image = Math.Max(0, Math.Min(nAx - 2, (int)Math.Round(i.z / koef)));
            ind_ct_image_sagit = Math.Max(0, Math.Min(nSag - 2, (int)Math.Round(i.x)));
            ind_ct_image_coronal = Math.Max(0, Math.Min(nCor - 2, (int)Math.Round(i.y)));
            ct_projections[0] = ctSliceFull.SlicesAxial_mat[ind_ct_image].Clone();
            ct_projections[1] = ctSliceFull.SlicesSagital[ind_ct_image_sagit].Clone();
            ct_projections[2] = ctSliceFull.SlicesCoronal[ind_ct_image_coronal].Clone();
        }

        /// <summary>точка модели внутри тела или стола по КТ: воксель не темнее thr (0..255, как в orig_model)</summary>
        public bool is_body(Point3d_GL p_model, byte thr)
        {
            if (orig_model == null || ctSliceFull == null) return false;
            var i = model_to_idx(p_model);
            int x = (int)Math.Round(i.x) - orig_model_offset[0], y = (int)Math.Round(i.y) - orig_model_offset[1], z = (int)Math.Round(i.z) - orig_model_offset[2];
            if (x < 0 || y < 0 || z < 0 || x >= orig_model.GetLength(0) || y >= orig_model.GetLength(1) || z >= orig_model.GetLength(2)) return false;
            return orig_model[x, y, z] >= thr;
        }

        /// <summary>границы объёма КТ в системе модели</summary>
        public bool model_bounds(out Point3d_GL mn, out Point3d_GL mx)
        {
            mn = new Point3d_GL(); mx = new Point3d_GL();
            if (orig_model == null || ctSliceFull == null) return false;
            var o = new Point3d_GL(orig_model_offset[0], orig_model_offset[1], orig_model_offset[2]);
            mn = idx_to_model(o);
            mx = idx_to_model(o + new Point3d_GL(orig_model.GetLength(0) - 1, orig_model.GetLength(1) - 1, orig_model.GetLength(2) - 1));
            return true;
        }

        /// <summary>текущая точка пересечения трёх срезов в системе модели</summary>
        public Point3d_GL current_cross_point()
        {
            double koef = ctSliceFull.axial_koef > 0 ? ctSliceFull.axial_koef : 1;
            return idx_to_model(new Point3d_GL(ind_ct_image_sagit, ind_ct_image_coronal, ind_ct_image * koef));
        }
        public Mat draw_navig_frame(Mat mat, double frame_len, int ax = 0)//ax = 0, 1 ,2 -> x,y,z
        {
            var color_x = new MCvScalar(0, 0, 255);
            var color_y = new MCvScalar(0, 255, 0);
            var color_z = new MCvScalar(255, 0, 0);

            var tp0 = (new Point3d_GL(frame_len, 0, 0) + transf_work_mri) / ctSliceFull.pix_xy;
            var tp1 = (new Point3d_GL(0, frame_len, 0) + transf_work_mri) / ctSliceFull.pix_xy;
            var tp2 = (new Point3d_GL(0, 0, frame_len) + transf_work_mri) / ctSliceFull.pix_xy;
            var tpc = transf_work_mri / ctSliceFull.pix_xy;

            if (ax == 0)
            {
                var p1 = new Point((int)tpc.z, (int)tpc.y);
                var p2 = new Point((int)tp2.z, (int)tp2.y);
                var p3 = new Point((int)tp1.z, (int)tp1.y);
                CvInvoke.Line(mat, p1, p2, color_z, 1);
                CvInvoke.Line(mat, p1, p3, color_y, 1);
            }

            if (ax == 1)
            {
                var p1 = new Point((int)tpc.z, (int)tpc.x);
                var p2 = new Point((int)tp2.z, (int)tp2.x);
                var p3 = new Point((int)tp0.z, (int)tp0.x);
                CvInvoke.Line(mat, p1, p2, color_z, 1);
                CvInvoke.Line(mat, p1, p3, color_x, 1);
            }

            if (ax == 2)
            {
                var p1 = new Point((int)tpc.x, (int)tpc.y);
                var p2 = new Point((int)tp0.x, (int)tp0.y);
                var p3 = new Point((int)tp1.x, (int)tp1.y);
                CvInvoke.Line(mat, p1, p2, color_x, 1);
                CvInvoke.Line(mat, p1, p3, color_y, 1);
            }

            return mat;
        }
        public void redraw_navig_slices(List<NavigTarget> targets, ref Emgu.CV.UI.ImageBox imageBox_navig_axial, ref Emgu.CV.UI.ImageBox imageBox_navig_sagital, ref Emgu.CV.UI.ImageBox imageBox_navig_coronal)
        {

            var mats = new Mat[3];
            if (ctSliceFull == null) return;
            if (ind_ct_image < ctSliceFull.SlicesAxial_mat.Count - 1 && ind_ct_image >= 0 && ct_projections[0] != null)//axial
            {
                mats[0] = ct_projections[0].Clone();
                if (vision_navig_bin_area) mats[0] = DicomProcess.filter_bone_ct(mats[0], ct_bin_lvl, ct_gauss_size);
                else { CvInvoke.CvtColor(mats[0], mats[0], ColorConversion.Gray2Bgr); }


                if (vision_navig_work_area) mats[0] = draw_limits_lines(mats[0], limits_ps[0], limits_ps[1]);

                if (vision_navig_axis && !overlay_screen)
                {
                    CvInvoke.Line(mats[0], new Point(0, ind_ct_image_coronal), new Point(mats[0].Width, ind_ct_image_coronal), new MCvScalar(0, 0, 255), 2);//X
                    CvInvoke.Line(mats[0], new Point(ind_ct_image_sagit, 0), new Point(ind_ct_image_sagit, mats[0].Height), new MCvScalar(0, 255, 0), 2);//Y
                }
                if (vision_navig_ct_start_frame)
                {
                    mats[0] = draw_navig_frame(mats[0], main_frame_len, 2);
                }

                if (targets.Count > 0 && vision_navig_target_traj && !overlay_screen)
                {
                    mats[0] = draw_navig_targets(mats[0], targets, 2);
                }

                imageBox_navig_axial.Image = mats[0];
            }

            if (ind_ct_image_sagit < ctSliceFull.SlicesSagital.Count - 1 && ind_ct_image_sagit >= 0 && ct_projections[1] != null)
            {
                mats[1] = ct_projections[1].Clone();
                if (vision_navig_bin_area) mats[1] = DicomProcess.filter_bone_ct(mats[1], ct_bin_lvl, ct_gauss_size);
                else { CvInvoke.CvtColor(ct_projections[1], mats[1], ColorConversion.Gray2Bgr); }

                if (vision_navig_work_area) mats[1] = draw_limits_lines(mats[1], limits_ps[2], limits_ps[1]);

                if (vision_navig_axis && !overlay_screen)
                {
                    CvInvoke.Line(mats[1], new Point((int)(ind_ct_image * ctSliceFull.axial_koef), 0), new Point((int)(ind_ct_image * ctSliceFull.axial_koef), mats[1].Height), new MCvScalar(255, 0, 0), 2);//Z
                    CvInvoke.Line(mats[1], new Point(0, ind_ct_image_coronal), new Point(mats[1].Width, ind_ct_image_coronal), new MCvScalar(0, 0, 255), 2);//Y
                }
                if (vision_navig_ct_start_frame)
                {
                    mats[1] = draw_navig_frame(mats[1], main_frame_len, 0);
                }

                if (targets.Count > 0 && vision_navig_target_traj && !overlay_screen)
                {
                    mats[1] = draw_navig_targets(mats[1], targets, 0);
                }

                imageBox_navig_sagital.Image = mats[1];
            }

            if (ind_ct_image_coronal < ctSliceFull.SlicesCoronal.Count - 1 && ind_ct_image_coronal >= 0 && ct_projections[2] != null)
            {
                mats[2] = ct_projections[2].Clone();
                if (vision_navig_bin_area) mats[2] = DicomProcess.filter_bone_ct(mats[2], ct_bin_lvl, ct_gauss_size);
                else { CvInvoke.CvtColor(ct_projections[2], mats[2], ColorConversion.Gray2Bgr); }

                if (vision_navig_work_area) mats[2] = draw_limits_lines(mats[2], limits_ps[2], limits_ps[0]);

                if (vision_navig_axis && !overlay_screen)
                {
                    CvInvoke.Line(mats[2], new Point((int)(ind_ct_image * ctSliceFull.axial_koef), 0), new Point((int)(ind_ct_image * ctSliceFull.axial_koef), mats[2].Height), new MCvScalar(255, 0, 0), 2);//Z
                    CvInvoke.Line(mats[2], new Point(0, ind_ct_image_sagit), new Point(mats[2].Width, ind_ct_image_sagit), new MCvScalar(0, 255, 0), 2);//X
                }
                if (vision_navig_ct_start_frame)
                {
                    mats[2] = draw_navig_frame(mats[2], main_frame_len, 1);
                }
                if (targets.Count > 0 && vision_navig_target_traj && !overlay_screen)
                {
                    mats[2] = draw_navig_targets(mats[2], targets, 1);
                }
                CvInvoke.Rotate(mats[2], mats[2], RotateFlags.Rotate90Clockwise);
                CvInvoke.Flip(mats[2], mats[2], FlipType.Horizontal);
                imageBox_navig_coronal.Image = mats[2];
            }

        }

        public Mat draw_limits_lines(Mat mat, Point px, Point py)
        {
            var color_lines_area = new MCvScalar(0, 110, 255);
            var color_filling_area = new MCvScalar(0, 20, 40);
            if (mat == null) { Console.WriteLine("mat null"); return null; }

            var mat_rect = new Mat(mat.Size.Height, mat.Size.Width, DepthType.Cv8U, 3);
            mat_rect.SetTo(new MCvScalar(0, 0, 0));
            CvInvoke.Rectangle(mat_rect, new Rectangle(px.X, py.X, px.Y - px.X, py.Y - py.X), color_filling_area, -1);

            CvInvoke.Rectangle(mat_rect, new Rectangle(px.X, py.X, px.Y - px.X, py.Y - py.X), color_lines_area, 1);

            mat += mat_rect;
            return mat;
        }
        List<string> models_name = new List<string>();
        public Matrix<double> M_obj_to_camera1 = UtilMatr.eye_matr(4);
        public Matrix<double> M_self = UtilMatr.eye_matr(4);
        public void init_draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene)
        {
            models_name.Add(generate_model_name);
        }
        public void draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene, bool visible)
        {
            if (update_model)
            {
                voxel_model = new VoxelToStlGpu(graphic, orig_model.GetLength(0), orig_model.GetLength(1), orig_model.GetLength(2));
                voxel_model.SetVoxelData(orig_model, graphic, ct_gauss_size, (float)ctSliceFull.pix_xy);
                var gen_mesh = voxel_model.GenerateMesh_isoline(ct_bin_lvl);
                generate_model_name = graphic.add_buff_gl(gen_mesh[0], Color3d_GL.gray(), gen_mesh[1], PrimitiveType.Triangles, generate_model_name, false, false); models_name.Add(generate_model_name);
                update_model = false;

            }

            if (cur_scene == NavigSys.SceneType.camera1) graphic.buffersGl.setMatrobj(generate_model_name, 0, UtilMatr.to_matrix(M_obj_to_camera1 * M_self));
            else if (cur_scene == NavigSys.SceneType.model3d) graphic.buffersGl.setMatrobj(generate_model_name, 0, UtilMatr.to_matrix(M_self));
            for (int i = 0; i < models_name.Count; i++)
            {
                graphic.buffersGl.setVisibleobj(models_name[i], visible);
            }
        }
    }

    public class NavigTarget
    {



        public NavigTarget()
        {
            update_intrisic_param();
        }
        public float[] color = new float[3] { 0.1f, 0.1f, 0.1f };

        #region prop
        [Description("Цвет")]
        [Category("Название")]
        [DisplayName("Цвет")]
        public float[] Color
        {
            get { return color; }
            set { color = value; }
        }

        public string name;
        [Description("Название")]
        [Category("Название")]
        [DisplayName("Name")]
        public string Name
        {
            get { return name; }
            set { name = value; }
        }


        public double x;
        [Description("Точка входа X, мм (система модели). Меняет положение всей цели, направление сохраняется")]
        [Category("Вход, мм")]
        [DisplayName("Вход X")]
        [Editor(typeof(DoubleUpDownEditor), typeof(UITypeEditor))]
        public double X
        {
            get { return x; }
            set { x = value; update_intrisic_param(); }
        }

        public double y;
        [Description("Точка входа Y, мм (система модели). Меняет положение всей цели, направление сохраняется")]
        [Category("Вход, мм")]
        [DisplayName("Вход Y")]
        [Editor(typeof(DoubleUpDownEditor), typeof(UITypeEditor))]
        public double Y
        {
            get { return y; }
            set { y = value; update_intrisic_param(); }
        }

        public double z;
        [Description("Точка входа Z, мм (система модели). Меняет положение всей цели, направление сохраняется")]
        [Category("Вход, мм")]
        [DisplayName("Вход Z")]
        [Editor(typeof(DoubleUpDownEditor), typeof(UITypeEditor))]
        public double Z
        {
            get { return z; }
            set { z = value; update_intrisic_param(); }
        }

        public double a;
        [Description("Угол A, градусы (направление цели). Удобнее менять концом цели")]
        [Category("Углы, град")]
        [DisplayName("A")]
        [Editor(typeof(DoubleUpDownEditorAngle), typeof(UITypeEditor))]
        public double A
        {
            get { return a; }
            set { a = value; update_intrisic_param(); }
        }

        public double b;
        [Description("Угол B, градусы (направление цели). Удобнее менять концом цели")]
        [Category("Углы, град")]
        [DisplayName("B")]
        public double B
        {
            get { return b; }
            set { b = value; update_intrisic_param(); }
        }

        public double c;
        [Description("Угол C, градусы (направление цели). Удобнее менять концом цели")]
        [Category("Углы, град")]
        [DisplayName("C")]
        public double C
        {
            get { return c; }
            set { c = value; update_intrisic_param(); }
        }

        [Description("Конец цели X, мм. Вход остаётся на месте, меняются направление и длина L")]
        [Category("Конец, мм")]
        [DisplayName("Конец X")]
        [Editor(typeof(DoubleUpDownEditor), typeof(UITypeEditor))]
        public double TipX
        {
            get { return p2.x; }
            set { set_tip(new Point3d_GL(value, p2.y, p2.z)); }
        }
        [Description("Конец цели Y, мм. Вход остаётся на месте, меняются направление и длина L")]
        [Category("Конец, мм")]
        [DisplayName("Конец Y")]
        [Editor(typeof(DoubleUpDownEditor), typeof(UITypeEditor))]
        public double TipY
        {
            get { return p2.y; }
            set { set_tip(new Point3d_GL(p2.x, value, p2.z)); }
        }
        [Description("Конец цели Z, мм. Вход остаётся на месте, меняются направление и длина L")]
        [Category("Конец, мм")]
        [DisplayName("Конец Z")]
        [Editor(typeof(DoubleUpDownEditor), typeof(UITypeEditor))]
        public double TipZ
        {
            get { return p2.z; }
            set { set_tip(new Point3d_GL(p2.x, p2.y, value)); }
        }

        /// <summary>новый конец цели: вход на месте, направление и длина L - по концу</summary>
        public void set_tip(Point3d_GL tip)
        {
            var dir = tip - new Point3d_GL(x, y, z);
            double n = dir.magnitude();
            if (n < 0.5) return;
            var ang = NavigSys.target_angles_for_dir(dir);
            l = n; a = ang.x; b = ang.y; c = 0;
            update_intrisic_param();
            update_model = true;
        }

        /// <summary>новый вход цели: конец на месте, направление и длина L - по входу и концу</summary>
        public void set_entry_keep_tip(Point3d_GL entry)
        {
            var tip = p2;
            if ((tip - entry).magnitude() < 0.5) return;
            x = entry.x; y = entry.y; z = entry.z;
            update_intrisic_param();
            set_tip(tip);
        }

        public double d = 3;
        [Description("размер D")]
        [Category("Размер")]
        [DisplayName("D")]
        public double D
        {
            get { return d; }
            set { d = value; }
        }

        public double l = 50;
        [Description("размер L")]
        [Category("Размер")]
        [DisplayName("L")]
        public double L
        {
            get { return l; }
            set { l = value; update_intrisic_param(); }
        }
        #endregion
        public Matrix<double> M_self = UtilMatr.eye_matr(4);
        public Matrix<double> M_ct_to_obj = UtilMatr.eye_matr(4);
        public Matrix<double> M_obj_to_camera1 = UtilMatr.eye_matr(4);

        public Point3d_GL p1;
        public Point3d_GL p2;

        public void update_intrisic_param()
        {
            p1 = new Point3d_GL(x, y, z);
            p2 = new Point3d_GL(0, 0, l);
            M_self = UtilMatr.matrix_cv(new Point3d_GL(x, y, z), new Point3d_GL(a, b, c));
            p2 = M_self * p2;

        }
        public override string ToString()
        {
            return Name;
        }
        List<string> models_name = new List<string>();
        public bool update_model = false;
        public bool create_model = true;
        public void init_draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene)
        {

        }
        public float[] cilindr_mesh(float rad, int count, float height)
        {
            var mesh = new List<float>();
            var angle = 2 * Math.PI / count;
            var cur_angle = 0d;
            for (int i = 0; i < count; i++)
            {
                var p1x = (float)(rad * Math.Cos(cur_angle));
                var p1y = (float)(rad * Math.Sin(cur_angle));
                var p1 = new float[] { p1x, p1y, 0 };
                cur_angle += angle;
                var p2x = (float)(rad * Math.Cos(cur_angle));
                var p2y = (float)(rad * Math.Sin(cur_angle));
                var p2 = new float[] { p2x, p2y, 0 };
                var p3 = new float[] { 0, 0, 0 };
                mesh.AddRange(p1);
                mesh.AddRange(p2);
                mesh.AddRange(p3);




                var p1b = new float[] { p1x, p1y, height };
                var p2b = new float[] { p2x, p2y, height };
                var p3b = new float[] { 0, 0, height };
                mesh.AddRange(p1b);
                mesh.AddRange(p2b);
                mesh.AddRange(p3b);

                mesh.AddRange(p2b);
                mesh.AddRange(p1b);
                mesh.AddRange(p2);

                mesh.AddRange(p1);
                mesh.AddRange(p2);
                mesh.AddRange(p1b);


            }
            return mesh.ToArray();
        }
        public void draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene, bool visible)
        {
            if (update_model)
            {
                var cyl_mesh = cilindr_mesh((float)d / 2, 30, (float)l);
                name = graphic.add_buff_gl(cyl_mesh, new Color3d_GL(color[0], color[1], color[2]), null, PrimitiveType.Triangles, name, true, create_model);
                graphic.buffersGl.setlight(name, false);
                graphic.buffersGl.setTranspobj(name, 0.8f);
                create_model = false;
                update_model = false;
            }

            if (cur_scene == NavigSys.SceneType.camera1) graphic.buffersGl.setMatrobj(name, 0, UtilMatr.to_matrix(M_obj_to_camera1 * M_self));
            else if (cur_scene == NavigSys.SceneType.model3d) graphic.buffersGl.setMatrobj(name, 0, UtilMatr.to_matrix(M_self));


            for (int i = 0; i < models_name.Count; i++)
            {
                graphic.buffersGl.setVisibleobj(models_name[i], visible);
            }
        }
    }
    public class NavigRobotClient : TcpClientWrapper
    {

        public string _latestFrame;
        public object _lock = new object();
        public System.Windows.Forms.Timer _uiTimer;
        public int current_robot_turn = 0;
        public RobotFrame.RobotType robot_navig_type = RobotFrame.RobotType.RC5;


        public event Action<string> FrameUpdated;  // теперь имя события отражает суть
        string cur_pos = "";
        private string _currentFrame;
        public string CurrentFrame => _currentFrame;
        public int _messageCounter = 0;
        private DateTime _lastStatsTime = DateTime.UtcNow;
        public RobotFrame.RobotType robotType = RobotFrame.RobotType.RC5;

        public Matrix<double> M_base_in_world = UtilMatr.eye_matr(4);
        public Matrix<double> M_world_in_base = UtilMatr.eye_matr(4);
        /// <summary>база робота в системе камер из hand-eye (постоянная, на момент калибровки); M_base_in_world при живой базе меняется</summary>
        public Matrix<double> M_base_in_world_static;
        /// <summary>фланец в системе маркера на фланце (hand-eye [0]); постоянна, пока маркер не переставляли</summary>
        public Matrix<double> M_flange_in_marker;
        /// <summary>живая база по маркеру на фланце; сюда же пишется история поз робота с отметками времени</summary>
        public LiveRobotBase live_base;

        public int cur_turn = 0;

        public string[] real_robot_models_names;
        public string[] virt_robot_models_names;

        public Label label_navig_robot_status_pose;

        // ---------- служебные ответы робота (строки с префиксом, напр. "laser_tool ...") ----------
        /// <summary>строка служебного ответа робота, начиная с префикса ("laser_tool ok|..."); вызывается из потока приёма</summary>
        public event Action<string> ServiceLineReceived;
        string _svc_tail = "";
        /// <summary>laser_tool - результат калибровки TCP; laser_tcp / laser_log - ход калибровки TCP, запущенной из основного ПО</summary>
        static readonly string[] service_prefixes = { "laser_tool ", "laser_tcp ", "laser_log " };
        void scan_service_lines(string chunk)
        {
            // поток TCP режется произвольно: копим неполную последнюю строку
            var s = _svc_tail + chunk;
            var lines = s.Split('\n');
            _svc_tail = lines[lines.Length - 1];
            if (_svc_tail.Length > 4096) _svc_tail = "";
            for (int i = 0; i < lines.Length - 1; i++)
            {
                foreach (var pref in service_prefixes)
                {
                    int k = lines[i].IndexOf(pref);
                    if (k >= 0) { ServiceLineReceived?.Invoke(lines[i].Substring(k).Trim()); break; }
                }
            }
        }
        /// <summary>запросить у ПО робота результат последней калибровки TCP лазером (ответ - "laser_tool ...")</summary>
        public void request_laser_tool()
        {
            send_navig_robot(" laser_tool 1\n");
        }

        // ---------- оценка расстановки: виртуальный робот на другой базе и блок инструмента ----------
        /// <summary>модель сверлильного инструмента из STEP (неподвижная часть, каретка, сверло); null - нет</summary>
        public DrillToolModel drill_tool;
        /// <summary>показание подачи блока сверления, мм (+ - вглубь)</summary>
        public double feed_pos_mm;

        /// <summary>база виртуального робота в системе камер; null - как у реального</summary>
        public Matrix<double> M_base_in_world_virt;
        /// <summary>блок инструмента в системе фланца (рисуется на виртуальном роботе); null - не рисуется</summary>
        public Matrix<double> M_box_in_flange;
        string tool_box_name;

        /// <summary>каркас блока инструмента: size - размеры, центр задаётся M_box_in_flange; size = null - убрать</summary>
        string hit_mark_name;
        /// <summary>точка касания тела/стола (оценка расстановки) в системе камер; null - не показывать</summary>
        public double[] hit_mark_world;

        /// <summary>красный крест 3d в точке касания (точка в системе камер, мм)</summary>
        public void set_hit_mark(GraphicGL graphic, double[] p_world)
        {
            hit_mark_world = p_world;
            if (graphic == null || hit_mark_name != null || p_world == null) return;
            const float h = 40;
            var v = new float[] { -h, 0, 0, h, 0, 0, 0, -h, 0, 0, h, 0, 0, 0, -h, 0, 0, h };
            var c = new float[18];
            for (int i = 0; i < 6; i++) { c[i * 3] = 1f; c[i * 3 + 1] = 0f; c[i * 3 + 2] = 0f; }
            hit_mark_name = graphic.addMeshColor(v, c, PrimitiveType.Lines, "navig_place_hit");
            models_name.Add(hit_mark_name);
        }

        public void set_tool_box(GraphicGL graphic, Point3d_GL? size)
        {
            if (graphic == null) return;
            if (tool_box_name != null) { graphic.remove_buff_gl_id(tool_box_name); models_name.Remove(tool_box_name); tool_box_name = null; }
            if (size == null) return;
            double hx = size.Value.x / 2, hy = size.Value.y / 2, hz = size.Value.z / 2;
            var v = new List<float>();
            var c = new List<float>();
            int[][] e = { new[] { 0, 1 }, new[] { 1, 3 }, new[] { 3, 2 }, new[] { 2, 0 }, new[] { 4, 5 }, new[] { 5, 7 }, new[] { 7, 6 }, new[] { 6, 4 }, new[] { 0, 4 }, new[] { 1, 5 }, new[] { 2, 6 }, new[] { 3, 7 } };
            foreach (var ed in e)
                foreach (var k in ed)
                {
                    v.Add((float)((k & 1) != 0 ? hx : -hx)); v.Add((float)((k & 2) != 0 ? hy : -hy)); v.Add((float)((k & 4) != 0 ? hz : -hz));
                    c.Add(1f); c.Add(0.6f); c.Add(0f);
                }
            tool_box_name = graphic.addMeshColor(v.ToArray(), c.ToArray(), PrimitiveType.Lines, "navig_tool_box");
            models_name.Add(tool_box_name);
        }

        protected override void OnMessageReceived(string message)
        {
            //Interlocked.Increment(ref _messageCounter);
            _last_rx_ticks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (message != null && message.TrimStart().StartsWith("status"))
            {
                // PulseApp на связи, но сам робот к нему не подключён (он переподключается сам) - углов нет
                pulse_no_robot = message.Contains("norobot");
                return;
            }
            pulse_no_robot = false;
            if (message != null) scan_service_lines(message);
            if (message != null)
            {
                // время приёма - сразу, до разбора: по нему углы сопоставляются с кадрами камер
                long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
                var q = parse_last_pose_invariant(message);
                if (q != null) live_base?.AddRobotPose(ticks, q);
                _currentFrame = message;
                FrameUpdated?.Invoke(message);

            }
            _currentFrame = message;// Console.WriteLine($"Получено: {message}");


            /* try
             {
                 var frame = JsonSerializer.Deserialize<RobotFrame>(message);
                 if (frame != null)
                 {
                     _currentFrame = frame;
                     FrameUpdated?.Invoke(frame);
                 }
             }
             catch {  }*/
        }

        private void OnFrameUpdated(string frame)
        {
            lock (_lock) { _latestFrame = frame; }
        }

        // ---------- подключение к PulseApp с автоматическим переподключением ----------
        public string host = "10.10.10.3";
        public int port = 30006;
        /// <summary>нажато "Подключить" и не нажато "Отключить": связь держится, при обрыве - переподключение</summary>
        public bool want_connected;
        /// <summary>нет данных дольше - соединение считается повисшим и переподключается, с (PulseApp шлёт углы каждые 20 мс)</summary>
        public double rx_timeout_s = 3.0;
        public int reconnect_period_ms = 2000;
        public Label label_status;
        /// <summary>PulseApp на связи, но робот к нему не подключён</summary>
        public volatile bool pulse_no_robot;
        long _last_rx_ticks;
        bool _handlers, _connecting;
        DateTime _next_try = DateTime.MinValue;
        string _status_shown;

        void set_status(string text)
        {
            var l = label_status;
            if (l == null || l.IsDisposed) { Console.WriteLine("Робот: " + text); return; }
            if (l.InvokeRequired) { try { l.BeginInvoke((Action)(() => set_status(text))); } catch (Exception) { } return; }
            if (_status_shown == text) return;
            _status_shown = text;
            l.Text = text;
            Console.WriteLine("Робот: " + text);
        }

        double rx_age_s()
        {
            return (System.Diagnostics.Stopwatch.GetTimestamp() - System.Threading.Interlocked.Read(ref _last_rx_ticks)) / (double)System.Diagnostics.Stopwatch.Frequency;
        }

        private void OnDisconnected()
        {
            if (want_connected)
            {
                _next_try = DateTime.Now.AddMilliseconds(300);
                set_status("Связь с роботом потеряна - переподключение...");
            }
            else set_status("Отключён");
        }

        /// <summary>кнопка "Подключить": подключиться (или переподключиться) и дальше держать связь</summary>
        async public Task connect_start()
        {
            if (!_handlers)
            {
                _handlers = true;
                _uiTimer = new System.Windows.Forms.Timer { Interval = 50 };
                _uiTimer.Tick += UiTimer_Tick;
                _uiTimer.Start();
                FrameUpdated += OnFrameUpdated;
                Disconnected += OnDisconnected;
            }
            want_connected = true;
            if (_connecting) return;
            if (IsConnected) await DisconnectAsync();   // повторное нажатие - переподключение
            await try_connect();
        }

        /// <summary>кнопка "Отключить": разорвать связь и не переподключаться</summary>
        public async Task disconnect_user()
        {
            want_connected = false;
            await DisconnectAsync();
            set_status("Отключён");
        }

        async Task try_connect()
        {
            if (_connecting) return;
            _connecting = true;
            set_status("Подключение к " + host + ":" + port + "...");
            try
            {
                await ConnectAsync(host, port);
                System.Threading.Interlocked.Exchange(ref _last_rx_ticks, System.Diagnostics.Stopwatch.GetTimestamp());
                _svc_tail = "";
                pulse_no_robot = false;
                set_status("Подключено к " + host);
            }
            catch (Exception ex)
            {
                _next_try = DateTime.Now.AddMilliseconds(reconnect_period_ms);
                set_status("Нет связи с роботом (" + ex.Message + ")" + (want_connected ? " - повтор через " + reconnect_period_ms / 1000 + " с" : ""));
            }
            finally { _connecting = false; }
        }

        async Task reconnect_now(string reason)
        {
            set_status(reason + " - переподключение...");
            _connecting = true;
            try { await DisconnectAsync(); }
            catch (Exception) { }
            finally { _connecting = false; }
            if (want_connected) await try_connect();
        }

        void watch_connection()
        {
            if (!want_connected || _connecting) return;
            if (IsConnected)
            {
                double age = rx_age_s();
                if (age > rx_timeout_s) { var _ = reconnect_now("Нет данных от робота " + Math.Round(age, 1) + " с"); return; }
                set_status(pulse_no_robot ? "Подключено к PulseApp, но робот к нему не подключён (PulseApp подключается сам)" : "Подключено к " + host);
            }
            else if (DateTime.Now >= _next_try)
            {
                var _ = try_connect();
            }
        }
        public async Task SendFrameAsync(RobotFrame frame)
        {
            string json = JsonSerializer.Serialize(frame);
            await SendAsync(json);
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            watch_connection();
            string frame;
            lock (_lock) { frame = _latestFrame; }
            if (frame != null)
            {
                if (frame.Count(',') % 5 == 0 && frame.Count(',') >= 5) label_navig_robot_status_pose.Text = str_pose_one(frame);
                else { Console.WriteLine(frame.Count(',')); };
            }
        }
        Matrix4x4f[] ms = new Matrix4x4f[8];
        List<string> models_name = new List<string>();

        List<string> virt_robot_name = new List<string>();
        List<string> real_robot_name = new List<string>();
        public void init_draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene)
        {

            var color_arm = Color3d_GL.black();
            var color_end = Color3d_GL.white();
            for (int i = 0; i <= 7; i++)
            {
                {
                    var k_size = 1;
                    if (i == 0) k_size = 1000;
                    var model_ax = new Model3d("models\\rc5\\" + i + ".stl", false, k_size);
                    var ax_name1 = graphic.add_buff_gl(model_ax, PrimitiveType.Triangles, real_robot_models + i); models_name.Add(ax_name1); real_robot_name.Add(ax_name1);
                    var ax_name2 = graphic.add_buff_gl(model_ax, PrimitiveType.Triangles, virt_robot_models + i); models_name.Add(ax_name2); virt_robot_name.Add(ax_name2);
                    graphic.buffersGl.setTranspobj(ax_name2, 0.5f);
                }

            }

            //var tool_name1 = graphic.add_buff_gl(new Model3d("models\\rc5\\test_tool.stl", false, 1), color_end, PrimitiveType.Triangles, "t2");
            // models_name.Add(tool_name1);
            var L21 = 156;
            var L31 = -148;

            var L1 = 172.5;
            var L2 = 405;
            var L3 = 370;
            var L4 = 139.8 + L21 + L31;
            var L5 = 139.8;
            var L6 = 141;


            ms[0] = UtilMatr.matrix(new Point3d_GL(0, 0, 20), new Point3d_GL(90, 90));
            ms[1] = UtilMatr.matrix(new Point3d_GL(0), new Point3d_GL(90, 0));
            ms[2] = UtilMatr.matrix(new Point3d_GL(0, -L1), new Point3d_GL(0, 180, 0));
            ms[3] = UtilMatr.matrix(new Point3d_GL(0), new Point3d_GL(0, 0, 90)) * UtilMatr.matrix(new Point3d_GL(0, -L1 - L2), new Point3d_GL(0)) * UtilMatr.matrix(new Point3d_GL(), new Point3d_GL(0, 180, 0));
            ms[4] = UtilMatr.matrix(new Point3d_GL(0), new Point3d_GL(0, 0, 90)) * UtilMatr.matrix(new Point3d_GL(0, -L1 - L2 - L3), new Point3d_GL(0)) * UtilMatr.matrix(new Point3d_GL(), new Point3d_GL(0, 180, 0));
            ms[5] = UtilMatr.matrix(new Point3d_GL(0), new Point3d_GL(90)) * UtilMatr.matrix(new Point3d_GL(0, -L1 - L2 - L3, L4), new Point3d_GL(0)) * UtilMatr.matrix(new Point3d_GL(), new Point3d_GL(0, 0, 0));
            ms[6] = UtilMatr.matrix(new Point3d_GL(0), new Point3d_GL(0, 180, 180)) * UtilMatr.matrix(new Point3d_GL(0, -L1 - L2 - L3 - L5, L4), new Point3d_GL(0)) * UtilMatr.matrix(new Point3d_GL(), new Point3d_GL(0, 0, 0));
            ms[7] = UtilMatr.matrix(new Point3d_GL(0), new Point3d_GL(0, 0, -90)) * UtilMatr.matrix(new Point3d_GL(0), new Point3d_GL(180, 0, 0)) * UtilMatr.matrix(new Point3d_GL(0, -L1 - L2 - L3 - L5, L4 + L6), new Point3d_GL(0)) * UtilMatr.matrix(new Point3d_GL(), new Point3d_GL(0, 0, 0));

            for (int i = 0; i < 8; i++)
            {
                graphic.buffersGl.setMatrobj(real_robot_name[i], 0, ms[i]);
                graphic.buffersGl.setMatrobj(virt_robot_name[i], 0, ms[i]);
            }
            //graphic.buffersGl.setMatrobj(tool_name1, 0, ms[7]);

            // оси инструмента (X красная, Y зелёная, Z синяя) у реального и виртуального робота
            var eye = UtilMatr.eye_matr(4);
            tool_frame_real = graphic.addFrame(eye, tool_frame_len, "tool_frame_real"); models_name.Add(tool_frame_real);
            tool_frame_virt = graphic.addFrame(eye, tool_frame_len, "tool_frame_virt"); models_name.Add(tool_frame_virt);
            force_arrow = add_force_arrow(graphic);

            set_conf_robot_pulse(new double[] { 0, 0, 0, 0, 0, 0 }, true, false);
            set_conf_robot_pulse(new double[] { 0, 0, 0, 0, 0, 0 }, true, true);
            //GL1.buffersGl.setTranspobj("t2", 0);

        }
        public void draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene, bool visible)
        {
            // база виртуального робота: своя (оценка расстановки) или как у реального
            var base_m = cur_scene == NavigSys.SceneType.camera1 && M_base_in_world != null ? M_base_in_world : UtilMatr.eye_matr(4);
            var base_v = base_m;
            // без навигации (моделирование) базы реального робота может не быть - призрак всё равно ставится на свою базу
            if (M_base_in_world_virt != null)
                base_v = cur_scene == NavigSys.SceneType.camera1 || M_base_in_world == null ? M_base_in_world_virt : UtilOpenCV.inv(M_base_in_world) * M_base_in_world_virt;
            var base_m_f = UtilMatr.to_matrix(base_m);
            var base_v_f = UtilMatr.to_matrix(base_v);
            for (int i = 0; i <= 7; i++)
            {
                graphic.buffersGl.setMatrobj(virt_robot_name[i], 0, base_v_f * qms_virt[i]);
                graphic.buffersGl.setMatrobj(real_robot_name[i], 0, base_m_f * qms[i]);
            }

            // оси инструмента: фланец (прямая кинематика) * инструмент во фланце
            set_tool_frame(graphic, tool_frame_real, base_m, q_real, q_real_rad);
            set_tool_frame(graphic, tool_frame_virt, base_v, q_virt, q_virt_rad);
            if (tool_box_name != null && M_box_in_flange != null && q_virt != null)
            {
                var Mf = flange_in_base(q_virt, q_virt_rad);
                if (Mf != null) graphic.buffersGl.setMatrobj(tool_box_name, 0, UtilMatr.to_matrix(base_v * Mf * M_box_in_flange));
            }
            set_force_arrow(graphic, base_m, visible);
            if (hit_mark_name != null)
            {
                bool show_hit = visible && hit_mark_world != null;
                graphic.buffersGl.setVisibleobj(hit_mark_name, show_hit);
                if (show_hit)
                {
                    var Ms = UtilMatr.eye_matr(4);
                    Ms[0, 3] = hit_mark_world[0]; Ms[1, 3] = hit_mark_world[1]; Ms[2, 3] = hit_mark_world[2];
                    if (cur_scene != NavigSys.SceneType.camera1 && M_base_in_world != null) Ms = UtilOpenCV.inv(M_base_in_world) * Ms;
                    graphic.buffersGl.setMatrobj(hit_mark_name, 0, UtilMatr.to_matrix(Ms));
                }
            }
            if (drill_tool != null)
            {
                var Mf = q_real != null && q_real.Length >= 6 ? flange_in_base(q_real, q_real_rad) : null;
                drill_tool.Draw(graphic, base_m, Mf, M_tool_in_flange, feed_pos_mm, visible);
            }

            for (int i = 0; i < models_name.Count; i++)
            {
                graphic.buffersGl.setVisibleobj(models_name[i], visible);
            }
        }

        /// <summary>инструмент во фланце (для показа осей инструмента); null - оси рисуются на фланце</summary>
        public Matrix<double> M_tool_in_flange;
        /// <summary>длина осей инструмента, мм</summary>
        public double tool_frame_len = 40;
        string tool_frame_real, tool_frame_virt;
        double[] q_real, q_virt;
        bool q_real_rad = true, q_virt_rad = true;

        // ---- вектор усилия на сверле (сверлильный узел): стрелка от кончика вдоль оси инструмента ----
        string force_arrow;
        /// <summary>длина стрелки, мм: + усилие сжатия (материал давит на сверло) - стрелка от кончика назад к фланцу</summary>
        public double force_arrow_len_mm = 0;
        /// <summary>положение подачи, мм: кончик сдвинут вдоль Z инструмента от точки инструмента</summary>
        public double force_arrow_tip_mm = 0;
        public bool force_arrow_visible = false;

        static string add_force_arrow(GraphicGL graphic)
        {
            // единичная стрелка вдоль +Z (длина 1, наконечник 3 мм поперёк) - растягивается матрицей по Z
            double h = 3, z = 0.8;
            var ps = new Point3d_GL[]
            {
                new Point3d_GL(0, 0, 0), new Point3d_GL(0, 0, 1),
                new Point3d_GL(0, 0, 1), new Point3d_GL(h, 0, z),
                new Point3d_GL(0, 0, 1), new Point3d_GL(-h, 0, z),
                new Point3d_GL(0, 0, 1), new Point3d_GL(0, h, z),
                new Point3d_GL(0, 0, 1), new Point3d_GL(0, -h, z),
            };
            var name = graphic.addLineMesh(ps, new Color3d_GL(1.0, 0.5, 0.0), "drill_force_arrow");
            graphic.buffersGl.setVisibleobj(name, false);
            return name;
        }

        void set_force_arrow(GraphicGL graphic, Matrix<double> base_m, bool visible)
        {
            if (force_arrow == null) return;
            bool show = visible && force_arrow_visible && q_real != null && q_real.Length >= 6 && Math.Abs(force_arrow_len_mm) > 0.5;
            graphic.buffersGl.setVisibleobj(force_arrow, show);
            if (!show) return;
            var M = flange_in_base(q_real, q_real_rad);
            if (M == null) return;
            if (M_tool_in_flange != null) M = M * M_tool_in_flange;
            var T = UtilMatr.eye_matr(4);
            T[2, 3] = force_arrow_tip_mm;            // кончик сверла при текущем положении подачи
            T[2, 2] = -force_arrow_len_mm;           // растяжение по Z, знак: сжатие - назад к фланцу
            graphic.buffersGl.setMatrobj(force_arrow, 0, UtilMatr.to_matrix(base_m * M * T));
        }

        void set_tool_frame(GraphicGL graphic, string name, Matrix<double> base_m, double[] q, bool rad)
        {
            if (name == null || q == null || q.Length < 6) return;
            var M = flange_in_base(q, rad);
            if (M == null) return;
            if (M_tool_in_flange != null) M = M * M_tool_in_flange;
            graphic.buffersGl.setMatrobj(name, 0, UtilMatr.to_matrix(base_m * M));
        }

        /// <summary>
        /// фланец в базе по углам в градусах - ровно так же, как в handeye_calibr_navig_frames
        /// (new RobotFrame(new Pose(q, false), robotType).getMatrix()), чтобы живая база была согласована с X из hand-eye
        /// </summary>
        public Matrix<double> flange_in_base_deg(double[] q_deg)
        {
            try { return new RobotFrame(new Pose(q_deg, false), robotType).getMatrix(); }
            catch (Exception) { return null; }
        }

        /// <summary>последняя полная строка "q1,q2,...,q6" из сообщения робота (градусы, десятичная точка); null - нет</summary>
        public static double[] parse_last_pose_invariant(string message)
        {
            var lines = message.Split('\n');
            for (int k = lines.Length - 1; k >= 0; k--)
            {
                var parts = lines[k].Trim().Split(',');
                if (parts.Length < 6) continue;
                var q = new double[6];
                bool ok = true;
                for (int i = 0; i < 6 && ok; i++)
                    ok = double.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out q[i]);
                if (ok) return q;
            }
            return null;
        }

        /// <summary>фланец в базе по углам суставов (та же кинематика, что в обратной задаче и hand-eye)</summary>
        public Matrix<double> flange_in_base(double[] q, bool rad)
        {
            try
            {
                var pos = RobotFrame.comp_forv_kinem(q, 6, rad, robotType);
                if (pos.m != null && pos.m.Rows == 4 && pos.m.Cols == 4) return pos.m;
                return RobotFrame.getMatrixPos(pos, robotType);
            }
            catch (Exception) { return null; }
        }
        Matrix4x4f[] qms_virt = new Matrix4x4f[8];
        Matrix4x4f[] qms = new Matrix4x4f[8];
        string real_robot_models = "ax_";
        string virt_robot_models = "ax_virt_";
        public void set_conf_robot_pulse(double[] q, bool rad = true, bool virt = false)
        {
            //Matrix<double> M_base_in_world = null,
            //var q = new double[6];
            if (q == null || q.Length < 6) return;
            if (!virt)
            {
                cur_ang = q;
                q_real = (double[])q.Clone(); q_real_rad = rad;
            }
            else
            {
                q_virt = (double[])q.Clone(); q_virt_rad = rad;
            }
            Matrix4x4f base_matrix = Matrix4x4f.Identity;
            if (M_base_in_world != null)
            {
                base_matrix = UtilMatr.to_matrix(M_base_in_world);
            }
            for (int i = 0; i <= 7; i++)
            {
                var mq = Matrix4x4f.Identity;
                if (i >= 2)
                {
                    var j = i - 1;
                    var fr = RobotFrame.comp_forv_kinem(q, j, rad, robotType, false);
                    mq = UtilMatr.matrix(fr.position, fr.rotation.toDegree());
                }
                if (virt)
                {
                    qms_virt[i] = mq * ms[i];
                }
                else
                {
                    qms[i] = mq * ms[i];
                }

            }


        }

        public async void send_navig_robot(string text)
        {
            try
            {
                if (!IsConnected)
                {
                    MessageBox.Show("Нет соединения.");
                    return;
                }

                await SendAsync(text);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка отправки: {ex.Message}");
            }
        }

        /// <summary>
        /// Скорость реакции робота в режиме servo: доля от максимальной скорости суставов (0.01..1).
        /// Действует сразу, в том числе во время движения; робот плавно разгоняется или тормозит до новой скорости.
        /// </summary>
        public void send_servo_speed(double speed)
        {
            speed = Math.Min(Math.Max(speed, 0.01), 1.0);
            // InvariantCulture: десятичная точка, иначе Python не прочитает "0,3"
            send_navig_robot(" speed " + speed.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "\n");
        }

        /// <summary>последняя поза, присланная роботом (углы суставов, градусы); null - ещё ничего не пришло</summary>
        public double[] get_actual_pose_deg()
        {
            string frame;
            lock (_lock) { frame = _latestFrame; }
            if (frame == null) return null;
            var s = str_pose_one(frame);
            if (s == null) return null;
            var parts = s.Split(',');
            if (parts.Length < 6) return null;
            var q = new double[6];
            for (int i = 0; i < 6; i++)
            {
                if (!double.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out q[i])) return null;
            }
            return q;
        }

        /// <summary>плавное ведение фланца по прямой (см. CartesianServo)</summary>
        public CartesianServo cart_servo;

        /// <summary>
        /// Запуск плавного ведения фланца по прямой из текущего положения робота.
        /// Робот перед этим должен быть в режиме servo (команда "ddd").
        /// robot_joint_speed - скорость ограничителя суставов на стороне робота: высокая, чтобы он только сглаживал
        /// шаги между позами, а скорость движения задавал CartesianServo.
        /// </summary>
        public bool start_cart_servo(double robot_joint_speed = 1.0)
        {
            if (cart_servo == null) cart_servo = new CartesianServo(this);
            var q = get_actual_pose_deg();
            if (q == null)
            {
                Console.WriteLine("start_cart_servo: от робота ещё не пришла текущая поза");
                return false;
            }
            send_servo_speed(robot_joint_speed);
            return cart_servo.Start(q);
        }

        public void stop_cart_servo()
        {
            cart_servo?.Stop();
        }

        /// <summary>новая цель для фланца (мм, углы как в RobotFrame для RC5); робот поедет к ней по прямой</summary>
        public void cart_servo_target(PositionRob target)
        {
            if (cart_servo == null || !cart_servo.IsRunning)
            {
                Console.WriteLine("cart_servo_target: ведение не запущено (start_cart_servo)");
                return;
            }
            cart_servo.SetTarget(target);
        }

        public string[] gen_poses_for_cal(double[] qs, Matrix<double> marker_frame, Matrix<double> prop_M_flange_in_marker)
        {
            var posrob = new RobotFrame(new Pose(qs, false), robotType);
            //test_handeye(marker_frame, posrob.getMatrix());
            cur_turn = RobotFrame.get_current_turn(qs, robotType, false);
            if (cur_turn < 0) return null;
            //var prop_M_flange_in_marker = new RobotFrame(55, 55, -30, 0.0, 0.0, 1.57).getMatrix();
            var prop_M_base_in_world = NavigSys.set_prop_pos_robot(marker_frame, posrob.getMatrix(), prop_M_flange_in_marker);
            M_base_in_world = prop_M_base_in_world;
            var prop_M_world_in_base = UtilOpenCV.inv(prop_M_base_in_world);
            var gen_Ms_frames_in_world = gen_frames_v2(marker_frame, 40, 0.7, 7);
            var gen_Ms_flange_in_base = new Matrix<double>[gen_Ms_frames_in_world.Length];

            var poses_str = new string[gen_Ms_frames_in_world.Length];


            var m_prev = UtilMatr.eye_matr(4);

            var q_start = new double[6];
            for (int k = 0; k < 6; k++) q_start[k] = qs[k] * Math.PI / 180;
            for (int i = 0; i < gen_Ms_frames_in_world.Length; i++)
            {
                gen_Ms_flange_in_base[i] = prop_M_world_in_base * gen_Ms_frames_in_world[i] * prop_M_flange_in_marker;
                var delt_cam_matr = UtilOpenCV.inv(m_prev) * gen_Ms_flange_in_base[i];
                Console.WriteLine(NavigSys.dist_matrix(delt_cam_matr));
                m_prev = gen_Ms_flange_in_base[i].Clone();


                var pose = RobotFrame.comp_inv_kinem_priv_rc5_real(new RobotFrame(gen_Ms_flange_in_base[i], robotType).frame, cur_turn);
                // обратная кинематика даёт углы с точностью до 360 град: берём ближайшие к стартовой позе,
                // иначе сустав (чаще 6-й около 0) крутится на целый оборот
                if (pose != null) pose = unwrap_near(pose, q_start);
                poses_str[i] = pose == null ? null : pose_to_str(pose, true);   // недостижимая поза - пропускается
            }


            return poses_str.Where(p => p != null).ToArray();
        }

        public void get_prop_pos(double[] qs, Matrix<double> marker_frame, Matrix<double> M_flange_in_marker = null)
        {
            var posrob = new RobotFrame(new Pose(qs, false), robotType);
            cur_turn = RobotFrame.get_current_turn(qs, robotType, false);

            if (M_flange_in_marker == null) M_flange_in_marker = new RobotFrame(55, 55, -30, 0.0, 0.0, 1.57).getMatrix();
            var _M_base_in_world = NavigSys.set_prop_pos_robot(marker_frame, posrob.getMatrix(), M_flange_in_marker);
            M_base_in_world = _M_base_in_world;

        }

        public static double[] parse_pose(string pose_str)
        {

            var pose = new double[6];

            pose_str = str_pose_one(pose_str);
            if (pose_str == null) return null;
            var pose_l = pose_str.Split(',');
            if (pose_l.Length < 6) return null;
            for (int i = 0; i < 6; i++)
            {
                pose[i] = Convert.ToDouble(pose_l[i]);
            }
            return pose;
        }

        public static string str_pose_one(string pose_str)
        {



            if (!pose_str.Contains(',')) return null;
            if (pose_str.Contains('\n'))
            {
                pose_str = pose_str.Replace("\n\n", "\n");
                pose_str = pose_str.Replace("\n\n", "\n");
                pose_str = pose_str.Trim();
                pose_str = pose_str.Split('\n')[0];
            }


            return pose_str;
        }
        /// <summary>углы q (рад), сдвинутые на целые обороты к ближайшим от q_ref (рад)</summary>
        public static double[] unwrap_near(double[] q, double[] q_ref)
        {
            if (q == null || q_ref == null) return q;
            var r = (double[])q.Clone();
            for (int i = 0; i < r.Length && i < q_ref.Length; i++)
            {
                while (r[i] - q_ref[i] > Math.PI) r[i] -= 2 * Math.PI;
                while (r[i] - q_ref[i] < -Math.PI) r[i] += 2 * Math.PI;
            }
            return r;
        }

        public static string pose_to_str(double[] pose, bool rad = true)
        {
            var pose_str = "";
            var pose_d = pose;
            if (rad)
            {
                pose_d = to_degree(pose);
            }
            for (int i = 0; i < pose.Length; i++)
            {
                if (i != 5) pose_str += Math.Round(pose_d[i], 4).ToString() + ",";
                else pose_str += Math.Round(pose_d[i], 4).ToString();
            }
            return pose_str;
        }

        static double[] to_degree(double[] vals)
        {
            if (vals == null) return null;
            if (vals.Length == 0) return null;
            var degree = new double[vals.Length];
            for (int i = 0; i < degree.Length; i++)
            {
                degree[i] = 180 * vals[i] / Math.PI;
            }
            return degree;
        }
        public void test_handeye(Matrix<double> start_M_marker_in_world, Matrix<double> start_M_flange_in_base)
        {
            var Ms_marker_in_world = gen_frames_v2(start_M_marker_in_world, 20.001, 0.5, 5);



            var real_M_flange_in_marker = new RobotFrame(52.3, 58.2, -28.4, 0.51, 0.82, -0.003).getMatrix();
            var prop_M_flange_in_marker = new RobotFrame(55, 55, -30, 0.5, 0.8).getMatrix();
            // -271.569051425043 - 471.1574661903 98.040136843397 51
            //- 271.694355768418 - 471.127457653968 98.0743107217747 52
            //- 271.824159505325 - 471.10296082707 98.0922115609049 53
            // var fr_p_flange_in_marker = new RobotFrame( -54.293, -32.924, 52.978, 2.652, -0.011, -3.131);

            var prop_M_marker_in_flange = UtilOpenCV.inv(prop_M_flange_in_marker);
            var real_M_marker_in_flange = UtilOpenCV.inv(real_M_flange_in_marker);
            var start_M_base_in_flange = UtilOpenCV.inv(start_M_flange_in_base);
            var start_M_world_in_marker = UtilOpenCV.inv(start_M_marker_in_world);
            var prop_M_base_in_world = start_M_marker_in_world * prop_M_flange_in_marker * start_M_base_in_flange;
            var prop_M_world_in_base = UtilOpenCV.inv(prop_M_base_in_world);
            var real_M_base_in_world = start_M_marker_in_world * real_M_flange_in_marker * start_M_base_in_flange;

            var prop_Ms_flange_in_base = new Matrix<double>[Ms_marker_in_world.Length];
            var real_Ms_marker_in_world = new Matrix<double>[Ms_marker_in_world.Length];

            var prop_Ms_base_in_flange = new Matrix<double>[Ms_marker_in_world.Length];
            var real_Ms_world_in_marker = new Matrix<double>[Ms_marker_in_world.Length];

            //UtilOpenCV.noise_matr();
            for (int i = 0; i < Ms_marker_in_world.Length; i++)
            {

                prop_Ms_flange_in_base[i] = prop_M_world_in_base * Ms_marker_in_world[i] * prop_M_flange_in_marker;
                real_Ms_marker_in_world[i] = real_M_base_in_world * prop_Ms_flange_in_base[i] * real_M_marker_in_flange;

                real_Ms_marker_in_world[i] = UtilOpenCV.noise_matr_transf_right_3p(real_Ms_marker_in_world[i], 100, 0, 0.1);

                prop_Ms_base_in_flange[i] = UtilOpenCV.inv(prop_Ms_flange_in_base[i]);
                real_Ms_world_in_marker[i] = UtilOpenCV.inv(real_Ms_marker_in_world[i]);
            }
            //StereoCamera.calibrate_stereo_rob_handeye_navig(real_Ms_marker_in_world, Ms_flange_in_base, real_M_marker_in_flange);

            StereoCamera.calibrate_stereo_rob_handeye_navig(prop_Ms_base_in_flange, real_Ms_marker_in_world, real_M_flange_in_marker);
            prin.t("fr_marker_in_flange_inv");
            prin.t(new RobotFrame(real_M_flange_in_marker).ToString());
        }

        static public Matrix<double>[] gen_frames_v2(Matrix<double> start_frame, double xyz_delt, double abc_delt, int count_one_axis = 5)
        {
            var fr_p = new RobotFrame(start_frame);

            var matrixes_gen = new List<Matrix<double>>();
            var xyz_delt_cur = -xyz_delt;
            var xyz_incr = 2 * xyz_delt / count_one_axis;

            var abc_delt_cur = -abc_delt;
            var abc_incr = 2 * abc_delt / count_one_axis;

            xyz_delt_cur = -xyz_delt;
            xyz_incr = 2 * xyz_delt / count_one_axis;

            abc_delt_cur = -abc_delt;
            abc_incr = 2 * abc_delt / count_one_axis;

            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.X += xyz_delt_cur;
                fp_gen.A += abc_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                xyz_delt_cur += xyz_incr;
                abc_delt_cur += abc_incr;
            }

            xyz_delt_cur = -xyz_delt;
            xyz_incr = 2 * xyz_delt / count_one_axis;

            abc_delt_cur = -abc_delt;
            abc_incr = 2 * abc_delt / count_one_axis;

            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.Y += xyz_delt_cur;
                fp_gen.B += abc_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                xyz_delt_cur += xyz_incr;
                abc_delt_cur += abc_incr;
            }

            xyz_delt_cur = -xyz_delt;
            xyz_incr = 2 * xyz_delt / count_one_axis;

            abc_delt_cur = -abc_delt;
            abc_incr = 2 * abc_delt / count_one_axis;

            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.Z += xyz_delt_cur;
                fp_gen.C += abc_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                xyz_delt_cur += xyz_incr;
                abc_delt_cur += abc_incr;
            }



            return matrixes_gen.ToArray();
        }

        public double[] pose_dest = new double[6];
        double angle_vel = 0.1;//degr/s
        public bool move = false;
        double pose_err = 0.1;
        public double[] cur_ang;
        public double[] cur_ang_dest = new double[6];
        public void handler_move()
        {
            //Console.WriteLine("handler");
            // if(connect_start)
            if (move)
            {
                Console.WriteLine("move");
                var dist_dest = angles_dist(cur_ang, pose_dest);
                if (dist_dest < 0)
                {
                    move = false;
                    Console.WriteLine("handler_move dist<0");
                }
                if (dist_dest < pose_err)
                {
                    move = false;
                    Console.WriteLine("dist_dest<pose_err");
                }
                else
                {
                    var delt = comp_delt_ang(cur_ang_dest, pose_dest, angle_vel);
                    cur_ang_dest = angles_sum(cur_ang_dest, delt);
                    if (cur_ang_dest == null)
                    {
                        Console.WriteLine("cur_ang_dest == null");
                        move = false;
                    }


                    if (move)
                    {

                        //Console.WriteLine(" posec " + pose_to_str(cur_ang_dest,false));
                        // Console.WriteLine(" posed " + pose_to_str(pose_dest, false));
                        send_navig_robot(" pose " + pose_to_str(cur_ang_dest, false));


                    }

                }

            }
            if (!move)
            {
                cur_ang_dest = cur_ang;
            }

        }

        public static double[] angles_sum(double[] pose1, double[] pose2)
        {
            if (pose1 == null || pose2 == null) return null;
            if (pose1.Length != pose2.Length) return null;
            var pose_sum = new double[pose1.Length];
            for (int i = 0; i < pose1.Length; i++)
            {
                pose_sum[i] = pose1[i] + pose2[i];
            }
            return pose_sum;
        }
        public static double angles_dist(double[] pose1, double[] pose2)
        {
            var dist = 0d;
            if (pose1 == null || pose2 == null) return -1;
            if (pose1.Length != pose2.Length) return -1;
            for (int i = 0; i < pose1.Length; i++)
            {
                dist += Math.Abs(pose1[i] - pose2[i]);
            }
            return dist;
        }
        public static double[] comp_delt_ang(double[] pose_cur, double[] pose_dest, double max_delt)
        {
            if (pose_cur == null || pose_dest == null) return null;
            if (pose_cur.Length != pose_dest.Length) return null;
            if (max_delt <= 0) return null;

            var delt_full = new double[pose_cur.Length];
            double max_d = 0;
            for (int i = 0; i < pose_cur.Length; i++)
            {
                delt_full[i] = pose_dest[i] - pose_cur[i];
                var delt_cur = Math.Abs(delt_full[i]);
                if (delt_cur > max_d) max_d = delt_cur;

            }
            if (max_d > max_delt)
            {
                var k = max_delt / max_d;
                for (int i = 0; i < delt_full.Length; i++)
                {
                    delt_full[i] = k * delt_full[i];
                }

            }

            return delt_full;
        }


    }


    public class NavigMarker
    {
        public int ind = -1;
        public double marker_size_mm = -1;
        public double near_dist = 1;
        public double far_dist = 1;
        public int size_circle = 1;
        public Point3d_GL[] ps_near;
        public Point3d_GL[] ps_far;

        static public NavigMarker get_marker_p1v2(int ind)
        {
            var marker = new NavigMarker();

            marker.ind = ind;
            marker.marker_size_mm = 10.8;
            marker.near_dist = 13.6;
            marker.far_dist = 100;
            marker.size_circle = 50;

            return marker;
        }

    }


    public class NavigTool
    {
        public NavigMarker marker;
        public enum ToolType { tp4_v1, tp1_v1 };
        public enum ToolFuncType { Registr, Model, Other };
        public Point3d_GL[] ps;
        public List<Point3d_GL> trace_tcp = new List<Point3d_GL>();
        int[] inds;
        int[] ind_aruco;
        int aruco_corner_num = 4;
        int aruco_number = 0;
        public ToolFuncType toolfunc = ToolFuncType.Other;

        Point3d_GL tcp;
        Point3d_GL rotate;

        public Matrix<double> matrix_frame = UtilMatr.eye_matr(4);
        public Matrix<double> matrix_frame_inv;
        public Matrix<double> matrix_model;
        public Matrix<double> matrix_model_inv;

        public Matrix<double> matrix_model_debug = UtilMatr.eye_matr(4);

        public string name_3d_model = "new_tool";
        public string path_3d_model = null;
        public string name_3d_model_debug = "new_debug_tool";
        public string path_3d_model_debug = null;
        public string name_3d_model_trace_tcp = "new_trace_tcp";

        public Matrix<double> matrix_tcp = UtilMatr.eye_matr(4);
        public ToolType tool_type;
        public List<List<Point3d_GL>> ps_for_registr = new List<List<Point3d_GL>>();

        /*
         * x down
         * y right 
         * 
         * y-> 
         * p1----------p0
         * 
         * x
         * ||    
         * \/
         * 
         * p2-----------p3

         * */

        public int ext_ind = -1;        // Ind инструмента из tools_navig.json
        public bool visible = false;
        /// <summary>номер кадра NavigSysVision и момент приёма (Stopwatch) последней внешней позы</summary>
        public long ext_frame = -1;
        public long ext_ticks;

        public void set_frame_external(Matrix<double> M)
        {
            matrix_frame = M.Clone();
            matrix_frame_inv = new Matrix<double>(4, 4);
            CvInvoke.Invert(matrix_frame, matrix_frame_inv, DecompMethod.LU);

            matrix_model = matrix_frame * matrix_tcp;
            matrix_model_inv = new Matrix<double>(4, 4);
            CvInvoke.Invert(matrix_model, matrix_model_inv, DecompMethod.LU);

            var o = new Point3d_GL(matrix_frame[0, 3], matrix_frame[1, 3], matrix_frame[2, 3]);
            ps = new Point3d_GL[] { o, o, o, o,                                   // точки маркеров здесь не нужны
                                new Point3d_GL(matrix_model[0, 3], matrix_model[1, 3], matrix_model[2, 3]), // ps[4] — TCP, нужен для регистрации
                                o };                                                              // ps[5] — начало системы инструмента
        }

        public NavigTool(int[] _inds, ToolType _tool_type, string _name_3d_model = null, string _path_3d_model = null, Matrix<double> _matrix_model_debug = null, string _path_3d_model_debug = null)
        {
            if (_inds == null) { Console.WriteLine("NavigTool _inds == null"); return; }
            aruco_number = _inds.Length;
            inds = new int[aruco_number];
            for (int i = 0; i < _inds.Length; i++)
            {
                inds[i] = _inds[i];
            }
            tool_type = _tool_type;
            if (_tool_type == ToolType.tp4_v1)
            {
                if (aruco_number != 4) Console.WriteLine("NavigTool inds.Length != 4 for ToolType.tp4_v1");
            }
            if (_tool_type == ToolType.tp1_v1)
            {
                if (aruco_number != 1) Console.WriteLine("NavigTool inds.Length != 1 for ToolType.tp1_v1");
            }
            if (_name_3d_model != null)
            {
                name_3d_model = _name_3d_model;
            }
            if (_path_3d_model != null)
            {
                path_3d_model = _path_3d_model;
            }
            if (_matrix_model_debug != null && _path_3d_model_debug != null)
            {
                matrix_model_debug = _matrix_model_debug;
                path_3d_model_debug = _path_3d_model_debug;
            }
            ind_aruco = comp_ind_table(inds);
        }
        public NavigTool(NavigMarker nmarker, ToolType _tool_type, string _name_3d_model = null, string _path_3d_model = null, Matrix<double> _matrix_model_debug = null, string _path_3d_model_debug = null)
        {
            if (nmarker == null) { Console.WriteLine("nmarker == null"); return; }

            marker = nmarker;
            aruco_number = 1;
            inds = new int[1];
            inds[0] = nmarker.ind;
            tool_type = _tool_type;
            if (_tool_type == ToolType.tp4_v1)
            {
                if (aruco_number != 4) Console.WriteLine("NavigTool inds.Length != 4 for ToolType.tp4_v1");
            }
            if (_tool_type == ToolType.tp1_v1)
            {
                if (aruco_number != 1) Console.WriteLine("NavigTool inds.Length != 1 for ToolType.tp1_v1");
            }
            if (_name_3d_model != null)
            {
                name_3d_model = _name_3d_model;
            }
            if (_path_3d_model != null)
            {
                path_3d_model = _path_3d_model;
            }
            if (_matrix_model_debug != null && _path_3d_model_debug != null)
            {
                matrix_model_debug = _matrix_model_debug;
                path_3d_model_debug = _path_3d_model_debug;
            }
            ind_aruco = comp_ind_table(inds);
        }
        static int[] comp_ind_table(int[] inds)
        {
            var max_ind = int.MinValue;
            for (int i = 0; i < inds.Length; i++)
            {
                max_ind = Math.Max(max_ind, inds[i]);
            }
            var table = new int[max_ind + 1];
            for (int i = 0; i < inds.Length; i++)
            {
                table[inds[i]] = i;
            }
            return table;
        }
        public double calibrate_markers(Point3d_GL[][][] ps_cal)//detect markerspos relative p1  //ps not filterd
        {
            var ps = filter_ps_array(ps_cal);
            if (ps == null) return -1;
            if (ps.Length < 4) return -1;


            return 0;
        }
        public Point3d_GL calibrate_tcp_4p(Point3d_GL[][][] ps_cal)//ps filterd
        {
            var ps = ps_cal;
            if (ps == null) return Point3d_GL.notExistP();
            if (ps.Length < 5) return Point3d_GL.notExistP();
            var ms = new List<Matrix<double>>();
            var ps_calc = new List<Point3d_GL>();
            for (int i = 0; i < 5; i++)
            {
                var m = get_frame(ps[i]);
                ms.Add(m);
                ps_calc.Add(new Point3d_GL(m[0, 3], m[1, 3], m[2, 3]));
            }


            var p_cenr = find_center_sphere_4p(ps_calc)[0];

            var p_cenr_2 = find_center_sphere_4p(ps_calc.GetRange(1, 4))[0];


            //Console.WriteLine("p_cenr: " + p_cenr);
            //Console.WriteLine("p_cenr2: " + p_cenr_2);

            var tcp_aver = new Matrix<double>(new double[,] {
                {0,0,0,0 },
                {0,0,0,0 },
                {0,0,0,0 },
                {0,0,0,0 }});
            int ps_count = 5;

            var tcp_list = new List<Matrix<double>>();
            for (int i = 0; i < ps_count; i++)
            {
                var m_inv = ms[i].Clone();

                CvInvoke.Invert(m_inv, m_inv, DecompMethod.Svd);

                var m_test = m_inv * ms[i];
                var tcp = new Matrix<double>(new double[,] {
                {1,0,0,p_cenr.x },
                {0,1,0,p_cenr.y },
                {0,0,1,p_cenr.z },
                {0,0,0,1 }});
                var m_tcp = m_inv * tcp;
                tcp_list.Add(m_tcp);
                tcp_aver += m_tcp;// m_inv* tcp
                //Console.WriteLine("m_inv * tcp");
                //prin.t(m_inv * tcp);

            }
            tcp_aver = tcp_aver / ps_count;
            var p_err = new Point3d_GL();

            for (int i = 0; i < ps_count; i++)
            {
                var p_i = new Point3d_GL(
                    Math.Abs(tcp_aver[0, 3] - tcp_list[i][0, 3]),
                    Math.Abs(tcp_aver[1, 3] - tcp_list[i][1, 3]),
                    Math.Abs(tcp_aver[2, 3] - tcp_list[i][2, 3]));
                p_err += p_i;
            }


            Console.WriteLine("Navig_calib p_err x y z: " + p_err / ps_count);



            this.matrix_tcp = tcp_aver;
            //Console.WriteLine("tcp_aver");
            //prin.t(tcp_aver);

            this.tcp = new Point3d_GL(tcp_aver[0, 3], tcp_aver[1, 3], tcp_aver[2, 3]);

            return this.tcp;
        }
        public Point3d_GL calibrate_tool_tcp_4p(Point3d_GL[][][] ps_cal)//ps filterd
        {
            var ps = ps_cal;
            if (ps == null) return Point3d_GL.notExistP();
            if (ps.Length < 5) return Point3d_GL.notExistP();
            var ms = new List<Matrix<double>>();
            var ps_calc = new List<Point3d_GL>();
            for (int i = 0; i < 5; i++)
            {
                var m = get_frame(ps[i]);
                if (m == null) continue;
                ms.Add(m);
                ps_calc.Add(new Point3d_GL(m[0, 3], m[1, 3], m[2, 3]));
            }


            var p_cenr = find_center_sphere_4p(ps_calc)[0];

            var p_cenr_2 = find_center_sphere_4p(ps_calc.GetRange(1, 4))[0];


            //Console.WriteLine("p_cenr: " + p_cenr);
            //Console.WriteLine("p_cenr2: " + p_cenr_2);

            var tcp_aver = new Matrix<double>(new double[,] {
                {0,0,0,0 },
                {0,0,0,0 },
                {0,0,0,0 },
                {0,0,0,0 }});
            int ps_count = 5;

            var tcp_list = new List<Matrix<double>>();
            for (int i = 0; i < ps_count; i++)
            {
                var m_inv = ms[i].Clone();

                CvInvoke.Invert(m_inv, m_inv, DecompMethod.LU);

                var m_test = m_inv * ms[i];
                var tcp = new Matrix<double>(new double[,] {
                {1,0,0,p_cenr.x },
                {0,1,0,p_cenr.y },
                {0,0,1,p_cenr.z },
                {0,0,0,1 }});
                var m_tcp = m_inv * tcp;
                tcp_list.Add(m_tcp);
                tcp_aver += m_tcp;// m_inv* tcp
                //Console.WriteLine("m_inv * tcp");
                //prin.t(m_inv * tcp);

            }
            tcp_aver = tcp_aver / ps_count;
            var p_err = new Point3d_GL();

            for (int i = 0; i < ps_count; i++)
            {
                var p_i = new Point3d_GL(
                    Math.Abs(tcp_aver[0, 3] - tcp_list[i][0, 3]),
                    Math.Abs(tcp_aver[1, 3] - tcp_list[i][1, 3]),
                    Math.Abs(tcp_aver[2, 3] - tcp_list[i][2, 3]));
                p_err += p_i;
            }


            Console.WriteLine("Navig_calib p_err x y z: " + p_err / ps_count);



            this.matrix_tcp = tcp_aver;
            //Console.WriteLine("tcp_aver");
            //prin.t(tcp_aver);
            this.tcp = new Point3d_GL(tcp_aver[0, 3], tcp_aver[1, 3], tcp_aver[2, 3]);
            this.matrix_tcp = new Matrix<double>(new double[,] {
                {1,0,0,tcp.x },
                {0,1,0,tcp.y },
                {0,0,1,tcp.z },
                {0,0,0,1 }});
            this.tcp = new Point3d_GL(tcp_aver[0, 3], tcp_aver[1, 3], tcp_aver[2, 3]);

            return this.tcp;
        }
        public static Point3d_GL[] find_center_sphere_4p(List<Point3d_GL> points)
        {
            if (points == null || points.Count < 4)
                throw new ArgumentException("Необходимо минимум 4 точки.");

            double x1 = points[0].x, y1 = points[0].y, z1 = points[0].z;
            double x2 = points[1].x, y2 = points[1].y, z2 = points[1].z;
            double x3 = points[2].x, y3 = points[2].y, z3 = points[2].z;
            double x4 = points[3].x, y4 = points[3].y, z4 = points[3].z;

            // Вспомогательные величины U, V, W
            double U = (z1 - z2) * (x3 * y4 - x4 * y3) - (z2 - z3) * (x4 * y1 - x1 * y4);
            double V = (z3 - z4) * (x1 * y2 - x2 * y1) - (z4 - z1) * (x2 * y3 - x3 * y2);
            double W = (z1 - z3) * (x4 * y2 - x2 * y4) - (z2 - z4) * (x1 * y3 - x3 * y1);

            double denominator = U + V + W;
            if (Math.Abs(denominator) < 1e-12)
                throw new InvalidOperationException("Точки компланарны или сфера не определена.");

            // Вычисление компонент центра (Ax, Bx, Cx, Dx) и т.д.
            double squared1 = x1 * x1 + y1 * y1 + z1 * z1;
            double squared2 = x2 * x2 + y2 * y2 + z2 * z2;
            double squared3 = x3 * x3 + y3 * y3 + z3 * z3;
            double squared4 = x4 * x4 + y4 * y4 + z4 * z4;

            double Ax = squared1 * (y2 * (z3 - z4) + y3 * (z4 - z2) + y4 * (z2 - z3));
            double Bx = squared2 * (y3 * (z4 - z1) + y4 * (z1 - z3) + y1 * (z3 - z4));
            double Cx = squared3 * (y4 * (z1 - z2) + y1 * (z2 - z4) + y2 * (z4 - z1));
            double Dx = squared4 * (y1 * (z2 - z3) + y2 * (z3 - z1) + y3 * (z1 - z2));

            double Ay = squared1 * (x2 * (z3 - z4) + x3 * (z4 - z2) + x4 * (z2 - z3));
            double By = squared2 * (x3 * (z4 - z1) + x4 * (z1 - z3) + x1 * (z3 - z4));
            double Cy = squared3 * (x4 * (z1 - z2) + x1 * (z2 - z4) + x2 * (z4 - z1));
            double Dy = squared4 * (x1 * (z2 - z3) + x2 * (z3 - z1) + x3 * (z1 - z2));

            double Az = squared1 * (x2 * (y3 - y4) + x3 * (y4 - y2) + x4 * (y2 - y3));
            double Bz = squared2 * (x3 * (y4 - y1) + x4 * (y1 - y3) + x1 * (y3 - y4));
            double Cz = squared3 * (x4 * (y1 - y2) + x1 * (y2 - y4) + x2 * (y4 - y1));
            double Dz = squared4 * (x1 * (y2 - y3) + x2 * (y3 - y1) + x3 * (y1 - y2));

            double x0 = 0.5 * (Ax - Bx + Cx - Dx) / denominator;
            double y0 = -0.5 * (Ay - By + Cy - Dy) / denominator;
            double z0 = 0.5 * (Az - Bz + Cz - Dz) / denominator;

            double radius = Math.Sqrt((x1 - x0) * (x1 - x0) +
                                      (y1 - y0) * (y1 - y0) +
                                      (z1 - z0) * (z1 - z0));

            return new Point3d_GL[]
            {
            new Point3d_GL(x0, y0, z0),
            new Point3d_GL(radius, radius, radius)
            };
        }

        public double calibrate_rot(Point3d_GL[][][] ps_cal)//ps not filterd
        {
            var ps = filter_ps_array(ps_cal);

            return 0;
        }

        public Matrix<double> get_frame(Point3d_GL[][] ps_finded, bool filtered = false)//ps not filterd
        {
            var ps = filter_ps(ps_finded);
            if (!check_aruko_ps(ps)) { return null; }
            if (tool_type == ToolType.tp4_v1)
            {
                return get_frame_tr4_v1(ps);
            }
            else if (tool_type == ToolType.tp1_v1)
            {
                return get_frame_tr1_v1(ps, filtered);
            }
            return null;
        }
        public Matrix<double> get_frame_tcp(Point3d_GL[][] ps_finded)//ps not filterd
        {
            var ps = filter_ps(ps_finded);
            if (!check_aruko_ps(ps)) { return null; }
            if (tool_type == ToolType.tp4_v1)
            {
                get_frame_tr4_v1(ps);
                return matrix_model;
            }
            if (tool_type == ToolType.tp1_v1)
            {
                get_frame_tr1_v1(ps);
                return matrix_model;
            }
            return null;
        }
        /*
         * x down
         * y right 
         * 
         * x - true axis
         * y-> 
         * p1----------p0
         * 
         * x
         * ||    
         * \/
         * 
         * p2-----------p3
         * */
        public Matrix<double> get_frame_tr4_v1(Point3d_GL[][] ps_finded)//ps filterd
        {
            var p0 = Point3d_GL.centr_mass(ps_finded[0]);
            var p1 = Point3d_GL.centr_mass(ps_finded[1]);
            var p2 = Point3d_GL.centr_mass(ps_finded[2]);
            var p3 = Point3d_GL.centr_mass(ps_finded[3]);

            var vx = (p2 - p1).normalize();
            var vyx = (p0 - p1).normalize();

            var vz = (vx | vyx).normalize();
            var vy = (vz | vx).normalize();
            matrix_frame = RobotFrame.matrix_basis_from_ps(new Point3d_GL[] { p0, p1, p2 });
            matrix_frame_inv = matrix_frame.Clone();
            CvInvoke.Invert(matrix_frame, matrix_frame_inv, DecompMethod.LU);

            if (tool_type == ToolType.tp4_v1)
            {
                matrix_model = matrix_frame * matrix_tcp;
            }
            matrix_model_inv = matrix_model.Clone();
            CvInvoke.Invert(matrix_model, matrix_model_inv, DecompMethod.LU);

            ps = new Point3d_GL[] { p0, p1, p2, p3, new Point3d_GL(matrix_model[0, 3], matrix_model[1, 3], matrix_model[2, 3]) };
            return matrix_frame;
        }

        int problem_counter = 0;
        int problem_max_count = 10;
        public Matrix<double> get_frame_tr1_v1(Point3d_GL[][] ps_finded, bool filtered = false)//ps filterd
        {
            var p0 = ps_finded[0][0];
            var p1 = ps_finded[0][3];
            var p2 = ps_finded[0][2];
            var p3 = ps_finded[0][1];


            var matrix_shift = UtilMatr.matrix_cv(new Point3d_GL(0, 0, -36.1), new Point3d_GL());

            var matrix_cur = RobotFrame.matrix_basis_from_ps_frame(new Point3d_GL[] { p0, p1, p3, (p1 + p3) / 2 }) * matrix_shift;

            // Console.WriteLine("dist: " + (p0 - p2).magnitude() + " " + (p0 - p1).magnitude() + " " + (p1 - p2).magnitude());
            //gauss_matrix(matrix_cur,filtered);
            matrix_frame = matrix_cur;
            matrix_frame_inv = matrix_frame.Clone();
            CvInvoke.Invert(matrix_frame, matrix_frame_inv, DecompMethod.LU);
            matrix_model = matrix_frame * matrix_tcp;
            matrix_model_inv = matrix_model.Clone();
            CvInvoke.Invert(matrix_model, matrix_model_inv, DecompMethod.LU);

            ps = new Point3d_GL[] { p0, p1, p2, p3,
                new Point3d_GL(matrix_model[0, 3], matrix_model[1, 3], matrix_model[2, 3]),
                new Point3d_GL(matrix_frame[0, 3], matrix_frame[1, 3], matrix_frame[2, 3]),
                new Point3d_GL((p0 - p1).magnitude(), (p0 - p2).magnitude(), (p2 - p1).magnitude())
            };

            /*var ps_ext = gen_3d_ps_other_corners(new Point3d_GL(9, 9, 0), 50, 100, matrix_frame);
            var ps_l = ps.ToList();
            ps_l.AddRange(ps_ext);
            ps = ps_l.ToArray();*/



            return matrix_frame;
        }

        void gauss_matrix(Matrix<double> matrix_cur, bool filtered)
        {
            if (matrix_frame != null && filtered && ps != null && ps.Length > 4)
            {
                var matrix_prev = matrix_frame.Clone();
                var p_cur = new Point3d_GL(matrix_cur[0, 3], matrix_cur[1, 3], matrix_cur[2, 3]);

                var dist_prev_cur = (p_cur - ps[5]).magnitude();
                //Console.WriteLine(dist_prev_cur);
                //Console.WriteLine(problem_counter);
                if (dist_prev_cur < 20 && problem_counter < problem_max_count)
                {
                    matrix_frame = matrix_frame + 0.5 * (matrix_cur - matrix_frame);
                    problem_counter = 0;

                }
                else
                {

                    problem_counter++;
                    if (problem_counter > problem_max_count)
                    {
                        problem_counter = 0;
                        matrix_frame = matrix_cur;

                    }

                }
            }
            else
            {
                matrix_frame = matrix_cur;
            }

        }

        static Point3d_GL[] gen_3d_ps_other_corners(Point3d_GL pc, double marker_size, double corner_lin_dist, Matrix<double> matrix_frame)
        {
            var ps_marker = new Point3d_GL[] { new Point3d_GL(0, 0, 0), new Point3d_GL(marker_size, 0, 0), new Point3d_GL(marker_size, marker_size, 0), new Point3d_GL(0, marker_size, 0) };
            var pc_marker = new Point3d_GL(marker_size / 2, marker_size / 2, 0);
            var ps_corn = Point3d_GL.add_arr(ps_marker, pc - pc_marker);

            var ps_corn_x = Point3d_GL.add_arr(ps_corn, new Point3d_GL(corner_lin_dist, 0, 0));
            var ps_corn_y = Point3d_GL.add_arr(ps_corn, new Point3d_GL(0, corner_lin_dist, 0));
            var ps_corn_xy = Point3d_GL.add_arr(ps_corn, new Point3d_GL(corner_lin_dist, corner_lin_dist, 0));

            var ps_l = new List<Point3d_GL>();
            ps_l.AddRange(ps_corn_x);
            ps_l.AddRange(ps_corn_y);
            ps_l.AddRange(ps_corn_xy);
            var ps_arr = Point3d_GL.multMatr(ps_l.ToArray(), matrix_frame);
            return ps_arr;
        }

        Point3d_GL[][][] filter_ps_array(Point3d_GL[][][] ps)
        {
            var ps_filtr = new List<Point3d_GL[][]>();
            for (int i = 0; i < ps.Length; i++)
            {
                var frame_ps_filtr = filter_ps(ps[i]);

                if (check_aruko_ps(frame_ps_filtr))
                {
                    ps_filtr.Add(frame_ps_filtr);
                }
            }
            return ps_filtr.ToArray();
        }

        Point3d_GL[][] filter_ps(Point3d_GL[][] ps)
        {
            if (ps == null) return null;
            var ps_filtr = new Point3d_GL[aruco_number][];
            for (int i = 0; i < ps_filtr.Length; i++)
            {
                ps_filtr[i] = new Point3d_GL[aruco_corner_num];
                for (int j = 0; j < ps_filtr[i].Length; j++)
                {

                    ps_filtr[i][j] = Point3d_GL.notExistP();
                }

            }

            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i] != null && ps[i].Length != 0)
                {
                    var cur_aruco_ind = ps[i][0].ind;
                    if (inds.Contains(cur_aruco_ind))
                    {
                        for (int j = 0; j < ps[i].Length; j++)
                        {
                            if (ps[i][j].ind_sec < aruco_corner_num)
                            {
                                ps_filtr[ind_aruco[cur_aruco_ind]][ps[i][j].ind_sec] = ps[i][j];
                            }
                        }
                    }
                }

            }



            return ps_filtr;
        }

        static bool check_aruko_ps(Point3d_GL[][] ps)
        {
            if (ps == null) return false;
            bool check_done = true;
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i] != null)
                {
                    for (int j = 0; j < ps[i].Length; j++)
                    {

                        if (!ps[i][j].exist) check_done = false;
                    }
                }
                else
                {
                    check_done = false;
                }

            }

            return check_done;
        }


        public void add_point_for_registr(int ind_p, Point3d_GL p)
        {
            if (ind_p < ps_for_registr.Count)
            {
                ps_for_registr[ind_p].Add(p * matrix_frame_inv);
            }
        }

        public void init_points_for_registr(int count_p)
        {
            ps_for_registr = new List<List<Point3d_GL>>();
            for (int i = 0; i < count_p; i++)
            {
                ps_for_registr.Add(new List<Point3d_GL>());
            }
        }

        public Point3d_GL[] get_points_for_registr_draw()
        {
            return Point3d_GL.multMatr(Point3d_GL.unifPoints2d(ps_for_registr).ToArray(), matrix_model);
        }
        List<string> models_name = new List<string>();
        /// <summary>оси системы инструмента в 3d, мм; 0 - не рисовать</summary>
        public double axes_len = 0;
        /// <summary>центры сфер маркера в системе инструмента (из tools_navig.json) - рисуются точками; null - нет</summary>
        public Point3d_GL[] marker_points;
        string name_axes, name_marker_points;

        public void init_draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene)
        {
            if (axes_len > 0)
            {
                name_axes = graphic.addFrame(UtilMatr.eye_matr(4), axes_len, "tool_axes_" + name_3d_model);
                models_name.Add(name_axes);
            }
            if (marker_points != null && marker_points.Length > 0)
            {
                name_marker_points = graphic.addPointMesh(marker_points, Color3d_GL.red(), "tool_pts_" + name_3d_model);
                models_name.Add(name_marker_points);
            }
            if (path_3d_model != null) { name_3d_model = graphic.add_buff_gl(new Model3d(path_3d_model), PrimitiveType.Triangles, name_3d_model); models_name.Add(name_3d_model); }
            if (path_3d_model_debug != null) { name_3d_model_debug = graphic.add_buff_gl(new Model3d(path_3d_model_debug), PrimitiveType.Triangles, name_3d_model_debug); models_name.Add(name_3d_model_debug); }
        }
        public void draw_model_3d(GraphicGL graphic, NavigSys.SceneType cur_scene, bool visible)
        {

            if (matrix_model != null && name_3d_model != null) graphic.buffersGl.setMatrobj(name_3d_model, 0, UtilMatr.to_matrix(matrix_model));
            if (matrix_frame != null && matrix_model_debug != null && path_3d_model_debug != null) graphic.buffersGl.setMatrobj(name_3d_model_debug, 0, UtilMatr.to_matrix(matrix_frame * matrix_model_debug));
            if (matrix_frame != null && name_axes != null) graphic.buffersGl.setMatrobj(name_axes, 0, UtilMatr.to_matrix(matrix_frame));
            if (matrix_frame != null && name_marker_points != null) graphic.buffersGl.setMatrobj(name_marker_points, 0, UtilMatr.to_matrix(matrix_frame));
            //Console.WriteLine("\n\n" + j);

            if (toolfunc == ToolFuncType.Registr)
            {
                var ps_all = get_points_for_registr_draw();
                if (ps_all != null)
                    if (ps_all.Length != 0)
                        graphic.addPointMesh(ps_all, Color3d_GL.red(), name_3d_model_trace_tcp, false);
            }

            for (int i = 0; i < models_name.Count; i++)
            {
                graphic.buffersGl.setVisibleobj(models_name[i], visible);
            }

            /*var ps_name = "ps_test" + j;
            glControl1.Invoke((MethodInvoker)(() => GL1.buffersGl.removeObj(ps_name)));
            glControl1.Invoke((MethodInvoker)(() => GL1.addFrame(navig_system.tools[j].matrix_frame, 50, ps_name)));*/
        }
    }


    public class NavigSys
    {
        public enum SceneType { model3d, camera1 };
        int aruko_max_ind = 1;

        //objs-------------------------------------------------
        public NavigTool[] tools;
        public List<NavigTarget> targets;
        public NavigRobotClient robot;
        public NavigModel model;
        public Scanner stereo;


        //registr-------------------------------------------------

        public int ind_model_instrument;
        public int ind_registr_instrument;

        //draw-------------------------------------------------
        public bool tools_vision = false;
        public bool targets_vision = false;
        public bool robot_vision = false;
        public bool model_vision = false;
        public bool camera_vision = false;
        public SceneType sceneType = SceneType.model3d;

        //cams-------------------------------------------------
        /* public int cam1_ind = 1;
         public int cam2_ind = 0;
         public int cam3_ind = 2;*/

        public int cam1_ind = 2;
        public int cam2_ind = 0;
        public int cam3_ind = 1;
        public static int cam_numbers = 3;
        public System.Drawing.PointF[][][] points2d_cams = new System.Drawing.PointF[cam_numbers][][];
        //-------------------------------------------------

        public NavigSys()
        {
            targets = new List<NavigTarget>();

        }

        static public bool refine_marker(NavigMarker marker, ref System.Drawing.PointF[][] ps, ref Mat im)
        {
            //im is gray
            var psf = PointF.toPointF(ps[marker.ind]);
            var ps_near = WarpWithSurroundingsPs_v2(ref im, psf, marker.marker_size_mm, marker.near_dist, marker.size_circle, true);
            var p0 = PointF.centr_mass(ps_near);
            if (ps_near == null) { return false; }
            var ps_far = WarpWithSurroundingsPs_v2(ref im, ps_near, marker.near_dist * 2, marker.far_dist, (int)(3 * marker.near_dist * marker.size_circle / marker.near_dist), false);
            if (ps_far == null) { return false; }
            var ps_refine = new PointF[]
            {      p0 ,
                ps_far[2],
                ps_far[1],
                ps_far[0],

            };
            ps[marker.ind] = PointF.toSystemPoint(ps_refine);
            if (im.NumberOfChannels != 3)
            {
                CvInvoke.CvtColor(im, im, ColorConversion.Gray2Bgr);
            }
            UtilOpenCV.drawPoints(im, PointF.toPoint(ps[marker.ind]), 255, 255, 0, 5, true);
            CvInvoke.PutText(im, marker.ind.ToString(), new Point(50, 50), FontFace.HersheySimplex, 2, new MCvScalar(255));

            /* 
             CvInvoke.Imshow("asd", im);
             CvInvoke.WaitKey();*/
            return true;
        }

        public System.Drawing.PointF[][] navigation_processing_get_points2d_3cam(ref Mat _mat, int cam_ind)
        {

            var points2d = new System.Drawing.PointF[aruko_max_ind][];
            var mat_orig = stereo.stereoCamera.cameraCVs[cam_ind].undist(_mat.Clone());
            var _mat_out = get_aruco_info(mat_orig, ref points2d);

            for (int i = 0; i < tools.Length; i++)
            {
                if (tools[i].marker != null)
                {
                    refine_marker(tools[i].marker, ref points2d, ref mat_orig);
                }
            }
            _mat = mat_orig;
            return points2d;
        }

        public Point3d_GL[][] navigation_processing_get_points3d_3cam(System.Drawing.PointF[][] points2d_1, System.Drawing.PointF[][] points2d_2, System.Drawing.PointF[][] points2d_3, Mat mat1 = null, Mat mat2 = null, Mat mat3 = null)
        {
            if (points2d_1 == null || points2d_2 == null || points2d_3 == null) return null;
            if (points2d_1.Length != points2d_2.Length || points2d_1.Length != points2d_3.Length) return null;
            var points3d = new Point3d_GL[points2d_1.Length][];
            for (int i = 0; i < points2d_1.Length; i++)
            {
                if (points2d_1[i] != null && points2d_2[i] != null && points2d_3[i] != null)
                {
                    if (points2d_1[i].Length != 0 && points2d_2[i].Length != 0 && points2d_3[i].Length != 0)
                    {


                        points3d[i] = stereo.stereoCamera.comp_points_3d_3cam(points2d_1[i], points2d_2[i], points2d_3[i], i);


                        if (i == 4)
                        {
                            // Console.WriteLine(" " + points3d[i][2].x + " " + points3d[i][2].y + " " + points3d[i][2].z + " ");
                            //UtilOpenCV.drawPoints(_mat_out1, PointF.toPoint(points_aruco1[i]), 255, 255, 0, 7, true);
                            //UtilOpenCV.drawPoints(_mat_out2, PointF.toPoint(points_aruco2[i]), 255, 255, 0, 7, true);

                            //Console.WriteLine(points_aruco1[i][2].X + " " +points_aruco1[i][2].Y + " " + points_aruco1[i][0].X + " " + points_aruco1[i][0].Y + " " + points_aruco1[i][3].X + " " + points_aruco1[i][3].Y + " " );
                            /* if(mat1!= null && mat2!= null && mat3 != null)
                             {
                                 mat1 = draw_points(points3d[i], mat1, 0, new MCvScalar(255, 0, 0));
                                 mat2 = draw_points(points3d[i], mat2, 1, new MCvScalar(255, 0, 0));
                                 mat3 = draw_points(points3d[i], mat3, 2, new MCvScalar(255, 0, 0));
                                 CvInvoke.Imshow("_mat_out1", mat1);
                                 CvInvoke.Imshow("_mat_out2", mat2);
                                 CvInvoke.Imshow("_mat_out3", mat3);
                                 // CvInvoke.Imshow("_mat_out2", _mat_out2);
                                 CvInvoke.WaitKey();
                             }*/

                        }
                    }
                    else
                    {
                        points3d[i] = null;
                    }
                }
                else
                {
                    points3d[i] = null;
                }
            }


            return points3d;
        }

        public Point3d_GL[][] navigation_processing_get_points3d(Mat _mat1, Mat _mat2, out Mat _mat_out1, out Mat _mat_out2)
        {

            System.Drawing.PointF[][] points_aruco1 = new System.Drawing.PointF[aruko_max_ind][];
            System.Drawing.PointF[][] points_aruco2 = new System.Drawing.PointF[aruko_max_ind][];

            Point3d_GL[][] points3d_aruco = new Point3d_GL[aruko_max_ind][];
            var mat1_orig = stereo.stereoCamera.cameraCVs[0].undist(_mat1.Clone());
            var mat2_orig = stereo.stereoCamera.cameraCVs[1].undist(_mat2.Clone());

            _mat_out1 = get_aruco_info(mat1_orig, ref points_aruco1);
            _mat_out2 = get_aruco_info(mat2_orig, ref points_aruco2);



            for (int i = 0; i < tools.Length; i++)
            {
                if (tools[i].marker != null)
                {
                    refine_marker(tools[i].marker, ref points_aruco1, ref mat1_orig);
                    refine_marker(tools[i].marker, ref points_aruco2, ref mat2_orig);
                }

            }


            for (int i = 0; i < points_aruco1.Length; i++)
            {
                if (points_aruco1[i] != null && points_aruco2[i] != null)
                {
                    if (points_aruco1[i].Length != 0 && points_aruco2[i].Length != 0)
                    {


                        points3d_aruco[i] = stereo.stereoCamera.comp_points_3d(points_aruco1[i], points_aruco2[i], i);
                        //Console.WriteLine(i + " " + points3d_aruco[i][0].x + " " + points3d_aruco[i][0].z + " ");

                        /*if(i==11)
                        {
                            
                            UtilOpenCV.drawPoints(_mat_out1, PointF.toPoint(points_aruco1[i]), 255, 255, 0, 7, true);
                            UtilOpenCV.drawPoints(_mat_out2, PointF.toPoint(points_aruco2[i]), 255, 255, 0, 7, true);

                            _mat_out1 = draw_points(points3d_aruco[i], _mat_out1, 0, new MCvScalar(255, 0, 0));
                             _mat_out2 = draw_points(points3d_aruco[i], _mat_out2, 1, new MCvScalar(255, 0, 0));

                            CvInvoke.Imshow("_mat_out1", _mat_out1);
                            CvInvoke.Imshow("_mat_out2", _mat_out2);
                            CvInvoke.WaitKey();
                        }*/
                    }
                    else
                    {
                        points3d_aruco[i] = null;
                    }
                }
                else
                {
                    points3d_aruco[i] = null;
                }
            }


            return points3d_aruco;
        }

        public static Mat WarpArucoArucoWithSurroundings(Mat image, int markerId, int markerOutputSize = 100, double marginFactor = 10, Dictionary.PredefinedDictionaryName dictionary = Dictionary.PredefinedDictionaryName.Dict4X4_50, Gray backgroundColor = default)
        {
            if (marginFactor < 0)
                throw new ArgumentException("marginFactor должно быть >= 0.", nameof(marginFactor));

            // if (backgroundColor == default)
            backgroundColor = new Gray(0d);

            // 1. Детектируем маркеры
            var arucoDict = new Dictionary(dictionary);
            var detectorParams = DetectorParameters.GetDefault();

            var corners = new VectorOfVectorOfPointF();
            var ids = new VectorOfInt();
            var rejected = new VectorOfVectorOfPointF();

            ArucoInvoke.DetectMarkers(image, arucoDict, corners, ids, detectorParams, rejected);

            // 2. Ищем нужный ID
            int index = -1;
            for (int i = 0; i < ids.Size; i++)
            {
                if (ids[i] == markerId)
                {
                    index = i;
                    break;
                }
            }

            if (index == -1)
                throw new Exception($"Маркер с ID {markerId} не найден.");

            System.Drawing.PointF[] srcPoints = corners[index].ToArray();

            // 3. Вычисляем размер выходного изображения и координаты маркера в центре
            int outputSize = (int)Math.Round(markerOutputSize * (1 + 2 * marginFactor));
            int offset = (int)Math.Round(marginFactor * markerOutputSize);
            int markerSize = markerOutputSize; // маркер будет точно этого размера

            System.Drawing.PointF[] dstPoints = new System.Drawing.PointF[]
            {
            new System.Drawing.PointF(offset, offset),
            new System.Drawing.PointF(offset + markerSize - 1, offset),
            new System.Drawing.PointF(offset + markerSize - 1, offset + markerSize - 1),
            new System.Drawing.PointF(offset, offset + markerSize - 1)
            };

            // 4. Вычисляем гомографию и применяем перспективное преобразование
            Mat homography = CvInvoke.FindHomography(srcPoints, dstPoints, RobustEstimationAlgorithm.Ransac);

            Mat warpedMat = new Mat();
            MCvScalar borderColor = new MCvScalar(backgroundColor.Intensity);
            CvInvoke.WarpPerspective(image, warpedMat, homography, new Size(outputSize, outputSize),
                Inter.Linear, Warp.Default, BorderType.Constant, borderColor);

            return warpedMat;
        }

        public static Mat WarpWithSurroundings(Mat image, System.Drawing.PointF[] srcPoints, int markerOutputSize = 100, double marginFactor = 10, Dictionary.PredefinedDictionaryName dictionary = Dictionary.PredefinedDictionaryName.Dict4X4_50, Gray backgroundColor = default)
        {
            // 3. Вычисляем размер выходного изображения и координаты маркера в центре
            int outputSize = (int)Math.Round(markerOutputSize * (1 + 2 * marginFactor));
            int offset = (int)Math.Round(marginFactor * markerOutputSize);
            int markerSize = markerOutputSize; // маркер будет точно этого размера

            System.Drawing.PointF[] dstPoints = new System.Drawing.PointF[]
            {
            new System.Drawing.PointF(offset, offset),
            new System.Drawing.PointF(offset + markerSize - 1, offset),
            new System.Drawing.PointF(offset + markerSize - 1, offset + markerSize - 1),
            new System.Drawing.PointF(offset, offset + markerSize - 1)
            };

            Mat homography = CvInvoke.FindHomography(srcPoints, dstPoints, RobustEstimationAlgorithm.Ransac);
            Mat warpedMat = new Mat();
            MCvScalar borderColor = new MCvScalar(backgroundColor.Intensity);
            CvInvoke.WarpPerspective(image, warpedMat, homography, new Size(outputSize, outputSize),
                Inter.Linear, Warp.Default, BorderType.Constant, borderColor);

            return warpedMat;
        }

        public static PointF[] WarpWithSurroundingsPs(ref Mat image, PointF[] srcPoints, double internal_size, double external_size, int markerOutputSize, bool negativ = true, Dictionary.PredefinedDictionaryName dictionary = Dictionary.PredefinedDictionaryName.Dict4X4_50, Gray backgroundColor = default)
        {
            if (srcPoints == null) return null;
            if (srcPoints.Length != 4) return null;
            //var orig_image = image.Clone();
            if (image.NumberOfChannels == 3)
            {
                CvInvoke.CvtColor(image, image, ColorConversion.Bgr2Gray);
            }
            if (internal_size == 0) return null;
            var k_pix = markerOutputSize / internal_size;
            int board = (int)((external_size + internal_size / 2) * k_pix);


            // 3. Вычисляем размер выходного изображения и координаты маркера в центре
            int outputSize = markerOutputSize + 2 * board;
            //var size_warp = 

            System.Drawing.PointF[] dstPoints = new System.Drawing.PointF[]
            {
                new System.Drawing.PointF(board, board),
                new System.Drawing.PointF(board + markerOutputSize , board),
                new System.Drawing.PointF(board + markerOutputSize, board + markerOutputSize ),
                new System.Drawing.PointF(board, board + markerOutputSize)
            };


            var pc = new PointF(outputSize / 2, outputSize / 2);
            Mat homography = CvInvoke.FindHomography(PointF.toSystemPoint(srcPoints), dstPoints, RobustEstimationAlgorithm.Ransac);
            Mat warpedMat = new Mat();
            MCvScalar borderColor = new MCvScalar(backgroundColor.Intensity);
            var homography_inv = homography.Clone();
            CvInvoke.Invert(homography_inv, homography_inv, DecompMethod.LU);
            CvInvoke.WarpPerspective(image, warpedMat, homography, new Size(outputSize, outputSize),
                Inter.Linear, Warp.Default, BorderType.Constant, borderColor);


            var im1 = warpedMat;
            //var warp_orig = warpedMat.Clone();

            CvInvoke.GaussianBlur(im1, im1, new Size(13, 13), -1);
            CvInvoke.AdaptiveThreshold(im1, im1, 255, AdaptiveThresholdType.MeanC, ThresholdType.BinaryInv, 13, 13);


            var x_pred = (external_size) * k_pix;
            var y_pred = (external_size) * k_pix;
            var ps2d_predict = new PointF[]
            {
                pc + new PointF((float)x_pred,(float)y_pred),
                pc + new PointF((float)-x_pred,(float)y_pred),
                pc + new PointF((float)-x_pred,(float)-y_pred),
                pc + new PointF((float)x_pred,(float)-y_pred),
            };
            if (!negativ)
            {
                ps2d_predict = new PointF[] {
                    pc + new PointF(-(float)x_pred, 0),
                    pc + new PointF(-(float)x_pred, (float)y_pred),
                    pc + new PointF(0, (float)y_pred),

                };

            }


            var ps_near = refine_contours(ps2d_predict, im1);

            //CvInvoke.CvtColor(warp_orig, warp_orig, ColorConversion.Gray2Bgr);
            //UtilOpenCV.drawPointsF(warp_orig, ps_near, 255, 0, 0, 3, true);
            if (!negativ)
            {
                // image = warp_orig;
            }
            //CvInvoke.Imshow("asd" + negativ, im1);
            //CvInvoke.WaitKey();
            if (ps_near == null) return null;
            var vpf_warp = new VectorOfPointF(PointF.toSystemPoint(ps_near));

            ps_near = PointF.toPointF(CvInvoke.PerspectiveTransform(PointF.toSystemPoint(ps_near), homography_inv));

            /* CvInvoke.WarpPerspective(vpf_warp, vpf_warp, homography_inv, new Size(outputSize, outputSize),
                 Inter.Linear, Warp.Default, BorderType.Constant, borderColor);*/





            return ps_near;
        }

        public static PointF[] WarpWithSurroundingsPs_v2(ref Mat image, PointF[] srcPoints, double internal_size, double external_size, int markerOutputSize, bool negativ = true, Dictionary.PredefinedDictionaryName dictionary = Dictionary.PredefinedDictionaryName.Dict4X4_50, Gray backgroundColor = default)
        {
            if (srcPoints == null) return null;
            if (srcPoints.Length != 4) return null;
            //var orig_image = image.Clone();
            if (image.NumberOfChannels == 3)
            {
                CvInvoke.CvtColor(image, image, ColorConversion.Bgr2Gray);
            }
            if (internal_size == 0) return null;
            var k_pix = markerOutputSize / internal_size;
            int board = (int)((external_size + internal_size / 2) * k_pix);


            // 3. Вычисляем размер выходного изображения и координаты маркера в центре
            int outputSize = markerOutputSize + 2 * board;
            //var size_warp = 

            System.Drawing.PointF[] dstPoints = new System.Drawing.PointF[]
            {
                new System.Drawing.PointF(board, board),
                new System.Drawing.PointF(board + markerOutputSize , board),
                new System.Drawing.PointF(board + markerOutputSize, board + markerOutputSize ),
                new System.Drawing.PointF(board, board + markerOutputSize)
            };


            var pc = new PointF(outputSize / 2, outputSize / 2);
            Mat homography = CvInvoke.FindHomography(PointF.toSystemPoint(srcPoints), dstPoints, RobustEstimationAlgorithm.Ransac);
            Mat warpedMat = new Mat();
            MCvScalar borderColor = new MCvScalar(backgroundColor.Intensity);
            var homography_inv = homography.Clone();
            if (homography_inv == null || homography_inv.GetData() == null) return null;
            CvInvoke.Invert(homography_inv, homography_inv, DecompMethod.LU);
            CvInvoke.WarpPerspective(image, warpedMat, homography, new Size(outputSize, outputSize),
                Inter.Linear, Warp.Default, BorderType.Constant, borderColor);


            var im1 = warpedMat;
            var warp_orig = warpedMat.Clone();

            //CvInvoke.GaussianBlur(im1, im1, new Size(13, 13), -1);
            //CvInvoke.AdaptiveThreshold(im1, im1, 255, AdaptiveThresholdType.MeanC, ThresholdType.BinaryInv, 13, 13);


            var x_pred = (external_size) * k_pix;
            var y_pred = (external_size) * k_pix;
            var ps2d_predict = new PointF[]
            {
                pc + new PointF((float)x_pred,(float)y_pred),
                pc + new PointF((float)-x_pred,(float)y_pred),
                pc + new PointF((float)-x_pred,(float)-y_pred),
                pc + new PointF((float)x_pred,(float)-y_pred),
            };
            if (!negativ)
            {
                ps2d_predict = new PointF[] {
                    pc + new PointF(-(float)x_pred, 0),
                    pc + new PointF(-(float)x_pred, (float)y_pred),
                    pc + new PointF(0, (float)y_pred),

                };

            }


            var ps_near = refine_contours_v2(ps2d_predict, im1);

            /* CvInvoke.CvtColor(warp_orig, warp_orig, ColorConversion.Gray2Bgr);
             UtilOpenCV.drawPointsF(warp_orig, ps_near, 255, 0, 0, 3, true);
             if (!negativ)
             {
                  image = warp_orig;
             }
             CvInvoke.Imshow("asd" + negativ, image);
             CvInvoke.WaitKey();*/
            if (ps_near == null) return null;
            var vpf_warp = new VectorOfPointF(PointF.toSystemPoint(ps_near));

            ps_near = PointF.toPointF(CvInvoke.PerspectiveTransform(PointF.toSystemPoint(ps_near), homography_inv));

            /* CvInvoke.WarpPerspective(vpf_warp, vpf_warp, homography_inv, new Size(outputSize, outputSize),
                 Inter.Linear, Warp.Default, BorderType.Constant, borderColor);*/





            return ps_near;
        }

        public static PointF[] refine_contours_v2(PointF[] pcs_predict, Mat _mat_out1n)
        {
            var ps = new System.Drawing.PointF[pcs_predict.Length];

            FindCircles.findCircles_v2(_mat_out1n, ref ps, new Size(5, 5), false);
            var psc = PointF.toPointF(ps);
            var ps2_predict = pcs_predict;
            if (psc == null) return null;
            if (psc.Length == 0) return null;

            if (ps2_predict == null) return null;
            if (ps2_predict.Length == 0) return null;

            //UtilOpenCV.drawPointsF(_mat_out1, PointF.toSystemPoint(ps2_predict), 128, 128, 128, 3);
            //UtilOpenCV.drawPointsF(_mat_out1, PointF.toSystemPoint(psc), 255, 255, 0, 3);

            for (int i = 0; i < ps2_predict.Length; i++)
            {
                var j_min = 0;
                var dist_min = double.MaxValue;
                for (int j = 0; j < psc.Length; j++)
                {
                    var cur_dist = (ps2_predict[i] - psc[j]).norm;
                    if (cur_dist < dist_min)
                    {
                        j_min = j;
                        dist_min = cur_dist;
                    }

                }
                ps2_predict[i] = psc[j_min];
            }


            //var ps_result = PointF.toSystemPoint(ps2_predict);

            /* UtilOpenCV.drawPointsF(_mat_out1n, ps2_predict, 255, 255, 255, 3, true);
             CvInvoke.Imshow("asd", _mat_out1n);
             CvInvoke.WaitKey();*/
            return ps2_predict;
        }

        public static PointF[] refine_contours(PointF[] pcs_predict, Mat _mat_out1n)
        {

            VectorOfVectorOfPoint contours = new VectorOfVectorOfPoint();
            Mat hier = new Mat();
            CvInvoke.FindContours(_mat_out1n, contours, hier, RetrType.Ccomp, ChainApproxMethod.ChainApproxSimple);
            //var conts = sameContours_cv(contours);
            // CvInvoke.CvtColor(_mat_out1, _mat_out1, ColorConversion.Gray2Bgr);
            contours = FindCircles.size_filter(contours, 3, 300);
            /*contours = FindCircles.only_same_centres_illum(contours, 2);
            contours = FindCircles.sameContours(contours, 0.3, 1);
            contours = FindCircles.illum_same_centres(contours, 3);*/
            var psc = PointF.toPointF(FindCircles.get_pc_conts(contours));
            //draw_conts_with_charachts(_mat_out1n.Clone(), contours);
            var ps2_predict = pcs_predict;
            if (psc == null) return null;
            if (psc.Length == 0) return null;

            if (ps2_predict == null) return null;
            if (ps2_predict.Length == 0) return null;

            //UtilOpenCV.drawPointsF(_mat_out1, PointF.toSystemPoint(ps2_predict), 128, 128, 128, 3);
            //UtilOpenCV.drawPointsF(_mat_out1, PointF.toSystemPoint(psc), 255, 255, 0, 3);

            for (int i = 0; i < ps2_predict.Length; i++)
            {
                var j_min = 0;
                var dist_min = double.MaxValue;
                for (int j = 0; j < psc.Length; j++)
                {
                    var cur_dist = (ps2_predict[i] - psc[j]).norm;
                    if (cur_dist < dist_min)
                    {
                        j_min = j;
                        dist_min = cur_dist;
                    }

                }
                ps2_predict[i] = psc[j_min];
            }


            //var ps_result = PointF.toSystemPoint(ps2_predict);

            /* UtilOpenCV.drawPointsF(_mat_out1n, ps2_predict, 255, 255, 255, 3, true);
             CvInvoke.Imshow("asd", _mat_out1n);
             CvInvoke.WaitKey();*/
            return ps2_predict;
        }

        public void navigation_processing_draw_points3d(Point3d_GL[] ps, ref Mat _mat_out1, ref Mat _mat_out2)
        {


        }

        public NavigTool precise_frame_comp(NavigTool tool, ref Mat _mat_out1, ref Mat _mat_out2)
        {
            if (tool.tool_type != NavigTool.ToolType.tp1_v1) return tool;
            var ps1 = precise_points_circles(tool, _mat_out1, 0);
            var ps2 = precise_points_circles(tool, _mat_out2, 1);

            var ps3d = stereo.stereoCamera.comp_points_3d(ps1, ps2);
            var ps_for_frame = new Point3d_GL[1][];
            if (ps3d == null) { return tool; }
            if (ps3d.Length != 3) { return tool; }
            var p4 = Point3d_GL.centr_mass(new Point3d_GL[] { tool.ps[0], tool.ps[1], tool.ps[2], tool.ps[3] });
            ps_for_frame[0] = new Point3d_GL[] { ps3d[1], ps3d[2], ps3d[0], p4 };

            _mat_out1 = draw_points(ps_for_frame[0], _mat_out1, 0, new MCvScalar(255, 0, 0));
            // _mat_out2 = draw_points(ps_for_frame[0], _mat_out2, 1, new MCvScalar(0, 255, 0));
            tool.get_frame_tr1_v1(ps_for_frame);


            return tool;
        }
        public Mat draw_points(Point3d_GL[] ps, Mat _mat_out1, int ind, MCvScalar color)
        {
            if (_mat_out1.NumberOfChannels != 3) { CvInvoke.CvtColor(_mat_out1, _mat_out1, ColorConversion.Gray2Bgr); }
            var mat_orig = _mat_out1.Clone();
            if (ps == null || ps.Length == 0) return null;
            var ps_draw = new PointF[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {

                var p3d_cam_0 = stereo.stereoCamera.cameraCVs[0].matrixSC * ps[i];
                if (ind == 1)
                {
                    p3d_cam_0 = stereo.stereoCamera.R_inv * p3d_cam_0;
                }
                if (ind == 2)
                {
                    p3d_cam_0 = stereo.stereoCamera.R2_inv * p3d_cam_0;
                }
                var p2d_0 = stereo.stereoCamera.cameraCVs[ind].point2DfromCam(p3d_cam_0);
                ps_draw[i] = new PointF(p2d_0.X, p2d_0.Y);


            }
            _mat_out1 = UtilOpenCV.drawPointsF(_mat_out1, ps_draw, (int)color.V2, (int)color.V1, (int)color.V0, 4, true);
            return _mat_out1;
        }
        public System.Drawing.PointF[] precise_points_circles(NavigTool tool, Mat _mat_out1, int ind)
        {
            var mat_orig = _mat_out1.Clone();
            var ps = tool.ps;
            if (ps == null || ps.Length == 0) return null;
            if (ps.Length != 17) return null;
            var ps2di_0 = new System.Drawing.Point[12];


            for (int i = 0; i < ps.Length; i++)
            {

                var p3d_cam_0 = stereo.stereoCamera.cameraCVs[0].matrixSC * ps[i];
                if (ind == 1)
                {
                    p3d_cam_0 = stereo.stereoCamera.R_inv * p3d_cam_0;
                }
                var p2d_0 = stereo.stereoCamera.cameraCVs[ind].point2DfromCam(p3d_cam_0);
                var p2di_0 = new System.Drawing.Point((int)p2d_0.X, (int)p2d_0.Y);
                //CvInvoke.DrawMarker(_mat_out1, p2di_0, new MCvScalar(0, 0, 255), MarkerTypes.Cross, 5);

                if (i > 4)
                {
                    ps2di_0[i - 5] = p2di_0;
                }

            }

            var ps2di_0_arr = new System.Drawing.Point[3][];
            ps2di_0_arr[0] = new System.Drawing.Point[4] { ps2di_0[0], ps2di_0[1], ps2di_0[2], ps2di_0[3] };
            ps2di_0_arr[1] = new System.Drawing.Point[4] { ps2di_0[4], ps2di_0[5], ps2di_0[6], ps2di_0[7] };
            ps2di_0_arr[2] = new System.Drawing.Point[4] { ps2di_0[8], ps2di_0[9], ps2di_0[10], ps2di_0[11] };

            var ps2di_0_arr_c = new System.Drawing.PointF[] {
                new System.Drawing.PointF((ps2di_0_arr[0][0].X+ ps2di_0_arr[0][2].X)/2,( ps2di_0_arr[0][0].Y + ps2di_0_arr[0][2].Y)/2),
                new System.Drawing.PointF((ps2di_0_arr[1][0].X+ ps2di_0_arr[1][2].X)/2,( ps2di_0_arr[1][0].Y + ps2di_0_arr[1][2].Y)/2),
                new System.Drawing.PointF((ps2di_0_arr[2][0].X+ ps2di_0_arr[2][2].X)/2,( ps2di_0_arr[2][0].Y + ps2di_0_arr[2][2].Y)/2),};

            var _mat_out1n = KeepInsidePolygonsAndFillOutside(mat_orig, ps2di_0_arr, new Bgr(0, 0, 0));

            CvInvoke.CvtColor(_mat_out1n, _mat_out1n, ColorConversion.Bgr2Gray);
            CvInvoke.GaussianBlur(_mat_out1n, _mat_out1n, new Size(5, 5), -1);
            CvInvoke.AdaptiveThreshold(_mat_out1n, _mat_out1n, 255, AdaptiveThresholdType.MeanC, ThresholdType.BinaryInv, 7, 7);


            VectorOfVectorOfPoint contours = new VectorOfVectorOfPoint();
            Mat hier = new Mat();
            CvInvoke.FindContours(_mat_out1n, contours, hier, RetrType.Ccomp, ChainApproxMethod.ChainApproxSimple);
            //var conts = sameContours_cv(contours);

            // CvInvoke.CvtColor(_mat_out1, _mat_out1, ColorConversion.Gray2Bgr);

            contours = FindCircles.size_filter(contours, 20, 3800);
            contours = FindCircles.only_same_centres_illum(contours, 2);

            var conts = FindCircles.sameContours(contours, 0.3, 1);
            conts = FindCircles.illum_same_centres(conts, 3);


            var psc = PointF.toPointF(FindCircles.get_pc_conts(conts));


            var ps2_predict = PointF.toPointF(ps2di_0_arr_c);
            if (psc == null) return null;
            if (psc.Length == 0) return null;

            if (ps2_predict == null) return null;
            if (ps2_predict.Length == 0) return null;

            //UtilOpenCV.drawPointsF(_mat_out1, PointF.toSystemPoint(ps2_predict), 128, 128, 128, 3);

            //UtilOpenCV.drawPointsF(_mat_out1, PointF.toSystemPoint(psc), 255, 255, 0, 3);

            for (int i = 0; i < ps2_predict.Length; i++)
            {
                var j_min = 0;
                var dist_min = double.MaxValue;
                for (int j = 0; j < psc.Length; j++)
                {
                    var cur_dist = (ps2_predict[i] - psc[j]).norm;
                    if (cur_dist < dist_min)
                    {
                        j_min = j;
                        dist_min = cur_dist;
                    }

                }
                ps2_predict[i] = psc[j_min];
            }


            var ps_result = PointF.toSystemPoint(ps2_predict);

            //UtilOpenCV.drawPointsF(_mat_out1, ps_result, 255, 255, 255, 3, true);

            return ps_result;
        }

        public static Mat draw_conts_with_charachts(Mat mat, VectorOfVectorOfPoint conts)
        {
            CvInvoke.CvtColor(mat, mat, ColorConversion.Gray2Bgr);
            Random random = new Random();
            if (conts == null) return mat;
            if (conts != null) CvInvoke.DrawContours(mat, conts, -1, new MCvScalar(0, 255, 0), 1, LineType.EightConnected);
            Console.WriteLine("__________");
            for (int i = 0; i < conts.Size; i++)
            {
                var area = CvInvoke.ContourArea(conts[i]);
                var cont_pc = FindCircles.findCentrCont(conts[i]);
                var cont_fig = FindCircles.sumHuMom(conts[i]);
                var cont_line = CvInvoke.ArcLength(conts[i], true);
                var f2 = area / cont_line;
                //if(cont_fig < 0.17 && cont_fig > 0.15)
                {
                    var text = " f: " + Math.Round(10 * cont_fig, 2) + " f2: " + Math.Round(10 * f2, 2) + " area: " + Math.Round(area, 2);
                    CvInvoke.PutText(mat, text, new System.Drawing.Point((int)cont_pc.X, (int)cont_pc.Y), FontFace.HersheyTriplex, 0.5, new MCvScalar(0, 0, 255));
                    CvInvoke.DrawMarker(mat, new System.Drawing.Point((int)cont_pc.X, (int)cont_pc.Y), new MCvScalar(255, 255, 0), MarkerTypes.Cross, 10);
                    Console.WriteLine(text);
                }

            }
            CvInvoke.PutText(mat, conts.Size.ToString(), new System.Drawing.Point(20, 30), FontFace.HersheyTriplex, 0.5, new MCvScalar(0, 0, 255));
            return mat;
        }

        public static Mat KeepInsidePolygonsAndFillOutside(Mat image, System.Drawing.Point[][] polygons, Bgr bgColor)
        {
            if (image == null)
                return image;
            if (image.Depth != DepthType.Cv8U || image.NumberOfChannels != 3)
                return image;

            // Если многоугольников нет — закрашиваем всё изображение
            if (polygons == null || polygons.Length == 0)
            {
                image.SetTo(new MCvScalar(bgColor.Blue, bgColor.Green, bgColor.Red));
                return image;
            }

            int width = image.Width;
            int height = image.Height;

            using (Mat mask = new Mat(height, width, DepthType.Cv8U, 1))
            {
                mask.SetTo(new MCvScalar(0));

                // Создаём обёртку для массива контуров
                using (VectorOfVectorOfPoint vvop = new VectorOfVectorOfPoint(polygons))
                {
                    // Заливаем многоугольники белым (255) на маске
                    CvInvoke.FillPoly(mask, vvop, new MCvScalar(255));
                }

                // Создаём фоновое изображение, полностью заполненное заданным цветом
                using (Mat background = new Mat(height, width, image.Depth, image.NumberOfChannels))
                {
                    background.SetTo(new MCvScalar(bgColor.Blue, bgColor.Green, bgColor.Red));

                    // Инвертируем маску – выделяем области СНАРУЖИ многоугольников
                    using (Mat maskInv = new Mat())
                    {
                        CvInvoke.BitwiseNot(mask, maskInv);

                        // Копируем фон в исходное изображение только там, где maskInv != 0
                        background.CopyTo(image, maskInv);
                    }
                }
            }
            return image;
        }


        public int number_registr_point_current = 0;
        public int current_registration_instrument = 1;
        public int current_model_instrument = 0;
        public bool registration_done = false;
        public int model_instrument = 1;
        public bool writing_registr_pos = false;
        public NavigSys navigation_processing_get_scene(Point3d_GL[][] ps, bool real_time = true)
        {
            for (int i = 0; i < tools.Length; i++)
            {
                tools[i].get_frame(ps, real_time);

                if (tools[i].toolfunc == NavigTool.ToolFuncType.Registr)
                {
                    if (writing_registr_pos && ps != null)
                    {
                        tools[i].add_point_for_registr(number_registr_point_current, tools[current_registration_instrument].ps[4]);
                    }

                }
            }
            update_matrix_model_to_camera1();
            update_ms_targets();
            update_ms_model();
            update_ms_robot();
            robot?.handler_move();
            return this;
        }

        public NavigSys navigation_processing_set_scene_external(NavigVisionClient vis, int max_age_ms = 100)
        {
            for (int i = 0; i < tools.Length; i++)
            {
                var pose = tools[i].ext_ind >= 0 ? vis.Get(tools[i].ext_ind, max_age_ms) : null;
                tools[i].visible = pose != null;
                if (pose != null)
                {
                    tools[i].set_frame_external(pose.M);
                    tools[i].ext_frame = pose.Frame;
                    tools[i].ext_ticks = pose.Ticks;
                }
            }

            // база робота по маркеру на фланце - до пересчёта целей, чтобы они считались по базе из этого же кадра
            update_live_base();

            if (writing_registr_pos && tools[current_registration_instrument].visible)
                for (int i = 0; i < tools.Length; i++)
                    if (tools[i].toolfunc == NavigTool.ToolFuncType.Registr && tools[i].visible)
                        tools[i].add_point_for_registr(number_registr_point_current,
                                                       tools[current_registration_instrument].ps[4]);

            update_matrix_model_to_camera1();
            surf_process_frame();          // уточнение регистрации указателем: сбор точек, калибровка кончика, расстояние до КТ
            update_ms_targets();
            update_ms_model();
            update_ms_robot();

            // по устаревшей позе робота не двигаем
            if (tools[current_model_instrument].visible)
                robot?.handler_move();
            return this;
        }


        public Matrix<double> matrix_model_to_camera1 = UtilMatr.eye_matr(4);
        //public Matrix<double> matrix_model_to_camera1 = UtilMatr.eye_matr(4);
        public void update_matrix_model_to_camera1()
        {
            if (registration_done)
            {
                var check_inds = current_model_instrument < tools.Length && current_model_instrument >= 0 && current_registration_instrument < tools.Length && current_registration_instrument >= 0;
                if (!check_inds) { Console.WriteLine("update_matrix_model_to_camera1 failed"); return; }
                matrix_model_to_camera1 = tools[current_model_instrument].matrix_frame * tools[current_model_instrument].matrix_tcp;
            }
        }
        public void update_ms_targets()
        {
            for (int i = 0; i < targets.Count; i++)
            {
                targets[i].M_obj_to_camera1 = matrix_model_to_camera1;
            }
        }

        public void update_ms_model()
        {
            model.M_obj_to_camera1 = matrix_model_to_camera1;
        }
        public void update_ms_robot()
        {

        }
        public int change_navig_current_model_instrument()
        {
            current_model_instrument++;
            if (tools != null)
                if (current_model_instrument >= tools.Length)
                {
                    current_model_instrument = 0;
                }
            return current_model_instrument;
        }

        public int change_navig_current_registration_instrument()
        {

            current_registration_instrument++;

            if (tools != null)
                if (current_registration_instrument >= tools.Length)
                {
                    current_registration_instrument = 0;
                }
            return current_registration_instrument;
        }

        public bool write_pos_registr_point_enable()
        {
            if (tools[current_model_instrument].ps_for_registr.Count == 0) tools[current_model_instrument].init_points_for_registr(model.registr_ps.Length);
            writing_registr_pos = !writing_registr_pos;
            return writing_registr_pos;
        }

        public int increment_number_registr_ps()
        {
            number_registr_point_current++;
            if (model.ctSliceFull != null)
                if (number_registr_point_current >= model.registr_ps.Length)
                {
                    number_registr_point_current = 0;
                }

            return number_registr_point_current;
        }
        public void registr_model()
        {
            var check_inds = current_model_instrument < tools.Length && current_model_instrument >= 0 && current_registration_instrument < tools.Length && current_registration_instrument >= 0;
            if (!check_inds) { Console.WriteLine("navig_registr_model check failed"); return; }
            current_model_instrument = 1;

            if (tools != null && model.generate_model_name != null)
            {

                var ps_reg = new Point3d_GL[] {
                new Point3d_GL(70,-71,-48),
                new Point3d_GL(70,-71,-26),
                new Point3d_GL(70,-19,-26),
                new Point3d_GL(70,-19,-48)};
                /*var ps_reg = new Point3d_GL[] {
                    Point3d_GL.centr_mass(navig_system.tools[current_model_instrument].ps_for_registr[0].ToArray()),
                    Point3d_GL.centr_mass(navig_system.tools[current_model_instrument].ps_for_registr[1].ToArray()),
                    Point3d_GL.centr_mass(navig_system.tools[current_model_instrument].ps_for_registr[2].ToArray()),
                    Point3d_GL.centr_mass(navig_system.tools[current_model_instrument].ps_for_registr[3].ToArray()),
                };*/
                var b1 = RobotFrame.matrix_basis_from_ps(model.registr_ps);
                var b2 = RobotFrame.matrix_basis_from_ps(ps_reg);
                var b1_inv = b1.Clone();
                CvInvoke.Invert(b1, b1_inv, DecompMethod.LU);

                //model_frame_matrix = UtilMatr.matrix_cv(new Point3d_GL(40, 40, 40), new Point3d_GL());
                var model_frame_matrix = b2 * b1_inv;
                prin.t("model_frame_matrix");
                prin.t(model_frame_matrix);
                //tools[current_model_instrument].name_3d_model = model.generate_model_name;
                tools[current_model_instrument].matrix_tcp = model_frame_matrix;
                model_instrument = current_model_instrument;
                registration_done = true;
            }
        }

        // ================= регистрация по маркеру, видимому на КТ =================
        public CtMarkerFinder.Result ct_marker_result;

        /// <summary>
        /// Находит на КТ сферы инструмента json_ind (из tools_navig.json) и регистрирует модель к нему:
        /// после этого модель и цели двигаются вместе с маркером.
        /// Нужно: загруженная КТ и model.generate_mesh(...) (заполняет model.orig_model),
        /// у инструмента в tools - ext_ind == json_ind.
        /// </summary>
        public CtMarkerFinder.Result registr_model_by_ct_marker(string tools_json, int json_ind = 0)
        {
            var res = new CtMarkerFinder.Result();
            if (model == null || model.orig_model == null || model.ctSliceFull == null) { res.error = "нет воксельной модели: загрузите КТ и постройте модель"; return res; }
            if (tools == null) { res.error = "нет инструментов"; return res; }
            int ti = -1;
            for (int i = 0; i < tools.Length; i++) if (tools[i].ext_ind == json_ind) { ti = i; break; }
            if (ti < 0) { res.error = "нет инструмента с ext_ind = " + json_ind; return res; }
            if (!System.IO.File.Exists(tools_json)) { res.error = "нет файла " + tools_json; return res; }

            var ref_ps = CtMarkerFinder.LoadToolPoints(tools_json, json_ind);
            if (ref_ps == null) { res.error = "в " + tools_json + " нет инструмента ind " + json_ind; return res; }

            res = CtMarkerFinder.FindMarker(model.orig_model, model.ctSliceFull.pix_xy, model.M_self, ref_ps);
            ct_marker_result = res;
            cad_in_model = null;
            if (res.error != null) { Console.WriteLine("registr_model_by_ct_marker: " + res.error); return res; }

            // matrix_tcp: модель -> система маркера (matrix_model_to_camera1 = matrix_frame * matrix_tcp)
            tools[ti].matrix_tcp = UtilOpenCV.inv(res.marker_in_model);
            current_model_instrument = ti;
            model_instrument = ti;
            registration_done = true;
            update_matrix_model_to_camera1();
            update_ms_targets();
            update_ms_model();
            prin.t("marker_in_model");
            prin.t(res.marker_in_model);
            return res;
        }

        /// <summary>
        /// Тестовые цели, выровненные по маркеру: по одной в центре каждой сферы, ось цели - вдоль оси Z маркера
        /// (из центра сферы на расстояние len). Плюс цель в начале системы маркера (точка 0).
        /// </summary>
        public List<NavigTarget> add_targets_ct_marker(double len = 50, bool clear = false)
        {
            var added = new List<NavigTarget>();
            var r = ct_marker_result;
            if (r == null || r.marker_in_model == null) { Console.WriteLine("add_targets_ct_marker: сначала registr_model_by_ct_marker"); return added; }
            if (targets == null) targets = new List<NavigTarget>();
            if (clear) targets.Clear();

            var M = r.marker_in_model;
            var dz = new Point3d_GL(M[0, 2], M[1, 2], M[2, 2]);   // ось Z маркера в системе модели
            var ang = target_angles_for_dir(dz);
            var colors = new float[][] {
                new float[]{1f,0.2f,0.2f}, new float[]{0.2f,1f,0.2f}, new float[]{0.2f,0.4f,1f},
                new float[]{1f,1f,0.2f}, new float[]{1f,0.2f,1f}, new float[]{0.2f,1f,1f} };
            for (int k = 0; k < r.order.Length; k++)
            {
                var c = r.spheres[r.order[k]].center;
                var t = new NavigTarget
                {
                    Name = "ct_sphere_" + k,
                    Color = colors[k % colors.Length],
                    L = len,
                    D = 3
                };
                t.x = c.x; t.y = c.y; t.z = c.z; t.a = ang.x; t.b = ang.y; t.c = 0;
                t.update_intrisic_param();
                t.M_obj_to_camera1 = matrix_model_to_camera1;
                targets.Add(t);
                added.Add(t);
            }
            return added;
        }

        /// <summary>углы A, B (градусы) для NavigTarget, чтобы ось цели (локальная Z) смотрела вдоль dir</summary>
        public static Point3d_GL target_angles_for_dir(Point3d_GL dir)
        {
            double n = Math.Sqrt(dir.x * dir.x + dir.y * dir.y + dir.z * dir.z);
            if (n < 1e-12) return new Point3d_GL(0, 0, 0);
            double dx = dir.x / n, dy = dir.y / n, dzz = dir.z / n;
            // Rx(a)*Ry(b)*(0,0,1) = (sin b, -sin a cos b, cos a cos b); на случай другого порядка/знака поворотов
            // в matrix_cv перебираем варианты и берём тот, что реально даёт нужное направление (так же, как NavigTarget считает p2)
            double r2d = 180 / Math.PI;
            double bx = Math.Asin(Math.Max(-1, Math.Min(1, dx))), ax = Math.Atan2(-dy, dzz);
            double ay = Math.Asin(Math.Max(-1, Math.Min(1, -dy))), by = Math.Atan2(dx, dzz);
            var cands = new Point3d_GL[] {
                new Point3d_GL(ax * r2d, bx * r2d, 0), new Point3d_GL(-ax * r2d, -bx * r2d, 0),
                new Point3d_GL(ay * r2d, by * r2d, 0), new Point3d_GL(-ay * r2d, -by * r2d, 0) };
            var best = cands[0];
            double best_err = double.MaxValue;
            foreach (var cnd in cands)
            {
                var M = UtilMatr.matrix_cv(new Point3d_GL(0, 0, 0), cnd);
                var z = M * new Point3d_GL(0, 0, 1);
                double e = (z.x - dx) * (z.x - dx) + (z.y - dy) * (z.y - dy) + (z.z - dzz) * (z.z - dzz);
                if (e < best_err) { best_err = e; best = cnd; }
            }
            return best;
        }

        public class NavigTargetDto
        {
            public string name { get; set; }
            public float[] color { get; set; }
            public double x { get; set; }
            public double y { get; set; }
            public double z { get; set; }
            public double a { get; set; }
            public double b { get; set; }
            public double c { get; set; }
            public double d { get; set; }
            public double l { get; set; }
            public double[] m_marker { get; set; }
            /// <summary>точка входа и конец цели в координатах пациента DICOM (LPS, мм): не зависят от обрезки модели</summary>
            public double[] entry_lps { get; set; }
            public double[] tip_lps { get; set; }
        }

        /// <summary>
        /// сохранить цели в json. x..c - в системе модели КТ; m_marker - поза цели относительно маркера
        /// (если маркер найден на КТ): по ней цели восстанавливаются, даже если КТ перезагружена или обрезана иначе.
        /// Оси маркера (axis_marker_*) не сохраняются.
        /// </summary>
        public void save_targets(string path)
        {
            var list = new List<NavigTargetDto>();
            Matrix<double> model_in_marker = null;
            if (ct_marker_result != null && ct_marker_result.marker_in_model != null)
                model_in_marker = UtilOpenCV.inv(ct_marker_result.marker_in_model);
            if (targets != null)
                foreach (var t in targets)
                {
                    if (t.name != null && t.name.StartsWith(axis_marker_prefix)) continue;
                    var dto = new NavigTargetDto { name = t.name, color = t.color, x = t.x, y = t.y, z = t.z, a = t.a, b = t.b, c = t.c, d = t.d, l = t.l };
                    if (model_in_marker != null) dto.m_marker = matr_to_arr(model_in_marker * t.M_self);
                    Point3d_GL pe, pt;
                    if (model != null && model.model_to_patient(t.p1, out pe) && model.model_to_patient(t.p2, out pt))
                    {
                        dto.entry_lps = new[] { pe.x, pe.y, pe.z };
                        dto.tip_lps = new[] { pt.x, pt.y, pt.z };
                    }
                    list.Add(dto);
                }
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new { targets = list }, Newtonsoft.Json.Formatting.Indented);
            System.IO.File.WriteAllText(path, json);
            Console.WriteLine("save_targets: " + list.Count + " -> " + path);
        }

        /// <summary>
        /// загрузить цели из json (append = false - заменить текущие).
        /// Если маркер найден на КТ и в файле есть m_marker - цели ставятся относительно маркера,
        /// иначе, если есть entry_lps/tip_lps и модель построена - по координатам пациента DICOM, иначе - по x..c модели.
        /// </summary>
        public List<NavigTarget> load_targets(string path, bool append = false)
        {
            var loaded = new List<NavigTarget>();
            if (!System.IO.File.Exists(path)) { Console.WriteLine("load_targets: нет файла " + path); return loaded; }
            var root = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(path));
            var arr = root["targets"] as Newtonsoft.Json.Linq.JArray;
            if (arr == null) return loaded;
            var marker_in_model = ct_marker_result?.marker_in_model;
            int by_marker = 0, by_lps = 0;
            foreach (var j in arr)
            {
                var dto = j.ToObject<NavigTargetDto>();
                var t = new NavigTarget();
                t.name = dto.name;
                if (dto.color != null && dto.color.Length == 3) t.color = dto.color;
                t.x = dto.x; t.y = dto.y; t.z = dto.z; t.a = dto.a; t.b = dto.b; t.c = dto.c; t.d = dto.d; t.l = dto.l;
                if (marker_in_model != null && dto.m_marker != null && dto.m_marker.Length == 16)
                {
                    set_target_pose(t, marker_in_model * arr_to_matr(dto.m_marker));
                    by_marker++;
                }
                else if (model != null && dto.entry_lps != null && dto.tip_lps != null && dto.entry_lps.Length == 3 && dto.tip_lps.Length == 3)
                {
                    Point3d_GL pe, pt;
                    if (model.patient_to_model(new Point3d_GL(dto.entry_lps[0], dto.entry_lps[1], dto.entry_lps[2]), out pe)
                        && model.patient_to_model(new Point3d_GL(dto.tip_lps[0], dto.tip_lps[1], dto.tip_lps[2]), out pt))
                    {
                        var dir = pt - pe;
                        if (dir.magnitude() > 1e-6)
                        {
                            if (dto.l <= 0) t.l = dir.magnitude();
                            set_target_pose(t, pe, dir);
                            by_lps++;
                        }
                    }
                }
                t.update_intrisic_param();
                t.M_obj_to_camera1 = matrix_model_to_camera1;
                t.create_model = true;
                t.update_model = true;
                loaded.Add(t);
            }
            if (targets == null) targets = new List<NavigTarget>();
            if (!append) targets.Clear();
            targets.AddRange(loaded);
            Console.WriteLine("load_targets: " + loaded.Count + " <- " + path + " (относительно маркера: " + by_marker + ", по координатам DICOM: " + by_lps + ")");
            return loaded;
        }

        static double[] matr_to_arr(Matrix<double> M)
        {
            var a = new double[16];
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) a[r * 4 + c] = M[r, c];
            return a;
        }
        static Matrix<double> arr_to_matr(double[] a)
        {
            var M = new Matrix<double>(4, 4);
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) M[r, c] = a[r * 4 + c];
            return M;
        }

        /// <summary>поставить цель по матрице в системе модели: начало - позиция, ось Z - направление цели</summary>
        public static void set_target_pose(NavigTarget t, Matrix<double> M_in_model)
        {
            var ang = target_angles_for_dir(new Point3d_GL(M_in_model[0, 2], M_in_model[1, 2], M_in_model[2, 2]));
            t.x = M_in_model[0, 3]; t.y = M_in_model[1, 3]; t.z = M_in_model[2, 3];
            t.a = ang.x; t.b = ang.y; t.c = 0;
            t.update_intrisic_param();
        }

        /// <summary>поставить цель: точка p (вход) и направление dir в системе модели</summary>
        public static void set_target_pose(NavigTarget t, Point3d_GL p, Point3d_GL dir)
        {
            var ang = target_angles_for_dir(dir);
            t.x = p.x; t.y = p.y; t.z = p.z;
            t.a = ang.x; t.b = ang.y; t.c = 0;
            t.update_intrisic_param();
        }

        // ================= тестовая модель: CAD (STL) -> модель КТ =================
        public const string axis_marker_prefix = "axis_marker_";
        /// <summary>система STL тестовой модели -> система модели КТ (по центрам 5 сфер)</summary>
        public Matrix<double> cad_in_model;
        public double cad_rms_mm = -1;

        /// <summary>совместить STL тестовой модели с КТ по найденным сферам (после registr_model_by_ct_marker)</summary>
        public bool registr_cad_test_model()
        {
            if (ct_marker_result == null || ct_marker_result.spheres == null) { Console.WriteLine("registr_cad_test_model: сначала найдите маркер на КТ"); return false; }
            var r = CtMarkerFinder.MatchSpheres(ct_marker_result.spheres, CtTestModel.SphereCenters);
            if (r.error != null) { Console.WriteLine("registr_cad_test_model: " + r.error); return false; }
            cad_in_model = r.marker_in_model;
            cad_rms_mm = r.rms_mm;
            Console.WriteLine("registr_cad_test_model: STL -> модель, СКО по сферам " + Math.Round(cad_rms_mm, 3) + " мм");
            prin.t(cad_in_model);
            return true;
        }

        /// <summary>
        /// цели по отверстиям тестовой модели: начало цели - вход в отверстие, ось - вглубь, L - глубина, D - диаметр.
        /// all_holes = false - только 2 наклонных и 3 отверстия d5.
        /// </summary>
        public List<NavigTarget> add_targets_test_model(bool all_holes = false)
        {
            var added = new List<NavigTarget>();
            if (cad_in_model == null && !registr_cad_test_model()) return added;
            if (targets == null) targets = new List<NavigTarget>();
            var M = cad_in_model;
            var colors = new float[][] {
                new float[]{1f,0.3f,0.1f}, new float[]{1f,0.8f,0.1f}, new float[]{0.2f,0.9f,0.3f},
                new float[]{0.2f,0.7f,1f}, new float[]{0.7f,0.3f,1f}, new float[]{1f,0.3f,0.7f} };
            int k = 0;
            foreach (var h in CtTestModel.Holes)
            {
                if (!h.main && !all_holes) continue;
                var p0 = M * new Point3d_GL(h.entry[0], h.entry[1], h.entry[2]);
                var p1 = M * new Point3d_GL(h.end[0], h.end[1], h.end[2]);
                var dir = p1 - p0;
                double len = Math.Sqrt(dir.x * dir.x + dir.y * dir.y + dir.z * dir.z);
                var t = new NavigTarget();
                t.name = h.name;
                t.color = colors[k++ % colors.Length];
                t.d = h.d;
                t.l = len;
                set_target_pose(t, p0, dir);
                t.M_obj_to_camera1 = matrix_model_to_camera1;
                t.update_model = true;
                targets.Add(t);
                added.Add(t);
            }
            Console.WriteLine("add_targets_test_model: целей " + added.Count);
            return added;
        }

        /// <summary>оси найденного маркера как 3 цели (X красная, Y зелёная, Z синяя), видны в 3d и на срезах КТ</summary>
        public List<NavigTarget> add_marker_axes_targets(double len = 40)
        {
            var added = new List<NavigTarget>();
            var Mm = ct_marker_result?.marker_in_model;
            if (Mm == null) return added;
            if (targets == null) targets = new List<NavigTarget>();
            targets.RemoveAll(t => t.name != null && t.name.StartsWith(axis_marker_prefix));
            var o = new Point3d_GL(Mm[0, 3], Mm[1, 3], Mm[2, 3]);
            string[] names = { "X", "Y", "Z" };
            var cols = new float[][] { new float[] { 1, 0, 0 }, new float[] { 0, 1, 0 }, new float[] { 0, 0, 1 } };
            for (int i = 0; i < 3; i++)
            {
                var t = new NavigTarget();
                t.name = axis_marker_prefix + names[i];
                t.color = cols[i];
                t.d = 1.5;
                t.l = len;
                set_target_pose(t, o, new Point3d_GL(Mm[0, i], Mm[1, i], Mm[2, i]));
                t.M_obj_to_camera1 = matrix_model_to_camera1;
                t.update_model = true;
                targets.Add(t);
                added.Add(t);
            }
            return added;
        }

        // ================= живая база робота по маркеру на фланце =================
        /// <summary>индекс в tools маркера на фланце робота; -1 - не используется (база постоянная из hand-eye)</summary>
        public int robot_marker_tool = -1;
        public LiveRobotBase live_base = new LiveRobotBase();
        /// <summary>
        /// живая база устарела - брать постоянную из hand-eye. false (по умолчанию) - цели в базе робота не выдаются,
        /// пока база не обновится: если стойку сдвинули, постоянная база неверна.
        /// </summary>
        public bool live_base_fallback_static = false;
        /// <summary>отчёт последней оценки задержки камер</summary>
        public string live_latency_report;
        long live_last_frame = long.MinValue;
        /// <summary>проверка без робота: эти углы (градусы) считаются текущей позой робота; null - углы от робота</summary>
        public double[] live_fake_q;

        public bool live_base_active => live_base != null && live_base.Enabled && tools != null && robot_marker_tool >= 0 && robot_marker_tool < tools.Length;

        public static double[,] to_arr4(Matrix<double> M)
        {
            if (M == null) return null;
            var a = new double[4, 4];
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) a[i, j] = M[i, j];
            return a;
        }

        public static Matrix<double> to_matr4(double[,] a)
        {
            if (a == null) return null;
            var M = new Matrix<double>(4, 4);
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) M[i, j] = a[i, j];
            return M;
        }

        // ================= уточнение регистрации по поверхности (указатель) =================
        /// <summary>индекс инструмента-указателя в tools (по умолчанию tool_marker)</summary>
        public int surf_pointer_tool = 0;
        /// <summary>облако поверхности КТ (система модели)</summary>
        public SurfaceRegistration surf;
        /// <summary>порог яркости поверхности на объёме КТ (0..255, как у воксельной модели)</summary>
        public int surf_threshold = 128;
        /// <summary>радиус шарика на конце указателя, мм (0 - острый кончик)</summary>
        public double surf_tip_radius = 0;
        /// <summary>новая точка пишется, если отошла от предыдущей больше чем на, мм</summary>
        public double surf_min_step_mm = 1.0;
        public bool surf_collecting = false;
        /// <summary>собранные точки кончика в системе маркера КТ (не зависят от регистрации и движения пациента)</summary>
        public List<double[]> surf_pts_marker = new List<double[]>();
        public SurfaceRegistration.Result surf_last;
        /// <summary>расстояние кончика до поверхности КТ в текущем кадре (с учётом радиуса), мм; NaN - нет</summary>
        public double surf_live_dist = double.NaN;
        public string surf_status = "";
        readonly Stack<Matrix<double>> surf_undo = new Stack<Matrix<double>>();
        long surf_last_frame = long.MinValue;

        // калибровка кончика указателя вращением вокруг лунки
        public bool surf_pivot_collecting = false;
        public List<double[,]> surf_pivot_frames = new List<double[,]>();
        public string surf_tip_file = "pointer_tip_navig.txt";

        bool surf_tool_ok(int i) => tools != null && i >= 0 && i < tools.Length;

        /// <summary>построить облако поверхности по всему объёму КТ (1-5 с)</summary>
        public string surf_build()
        {
            if (model == null || model.ctSliceFull == null) return "нет КТ";
            if (model.orig_model == null) model.generate_mesh(false);
            if (model.orig_model == null) return "нет воксельной модели";
            var t0 = DateTime.Now;
            surf = SurfaceRegistration.Build(model.orig_model, model.ctSliceFull.pix_xy, to_arr4(model.M_self), surf_threshold, out var err);
            if (surf == null) return "поверхность не построена: " + err;
            return "поверхность: " + surf.Count + " точек, порог " + surf_threshold + ", " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " с";
        }

        /// <summary>кончик указателя в системе маркера модели; null - оба не видны в одном кадре</summary>
        double[] surf_tip_in_model_marker()
        {
            if (!surf_tool_ok(surf_pointer_tool) || !surf_tool_ok(current_model_instrument)) return null;
            if (surf_pointer_tool == current_model_instrument) return null;
            var pt = tools[surf_pointer_tool];
            var mt = tools[current_model_instrument];
            if (!pt.visible || !mt.visible || pt.ext_frame != mt.ext_frame || pt.ps == null) return null;
            var tip = new[] { pt.ps[4].x, pt.ps[4].y, pt.ps[4].z };
            return SurfaceRegistration.Apply(SurfaceRegistration.InvRigid(to_arr4(mt.matrix_frame)), tip);
        }

        /// <summary>каждый кадр (после update_matrix_model_to_camera1)</summary>
        public void surf_process_frame()
        {
            if (!surf_tool_ok(surf_pointer_tool)) return;
            var pt = tools[surf_pointer_tool];
            if (pt.ext_frame == surf_last_frame) return;
            surf_last_frame = pt.ext_frame;

            if (surf_pivot_collecting && pt.visible)
            {
                var M = to_arr4(pt.matrix_frame);   // поза маркера указателя (без кончика)
                if (surf_pivot_frames.Count < 3000) surf_pivot_frames.Add(M);
            }

            var pm = surf_tip_in_model_marker();
            surf_live_dist = double.NaN;
            if (pm == null) return;

            if (surf_collecting)
            {
                bool add = surf_pts_marker.Count == 0;
                if (!add)
                {
                    var l = surf_pts_marker[surf_pts_marker.Count - 1];
                    double d = Math.Sqrt((pm[0] - l[0]) * (pm[0] - l[0]) + (pm[1] - l[1]) * (pm[1] - l[1]) + (pm[2] - l[2]) * (pm[2] - l[2]));
                    add = d >= surf_min_step_mm;
                }
                if (add) surf_pts_marker.Add(pm);
            }

            if (surf != null && registration_done)
            {
                var p_model = SurfaceRegistration.Apply(SurfaceRegistration.InvRigid(to_arr4(tools[current_model_instrument].matrix_tcp)), pm);
                var d = surf.SignedDistance(p_model, 15);
                surf_live_dist = double.IsNaN(d) ? double.NaN : d - surf_tip_radius;
            }
        }

        /// <summary>собранные точки в системе модели по текущей регистрации</summary>
        public List<double[]> surf_points_model()
        {
            var r = new List<double[]>();
            if (!surf_tool_ok(current_model_instrument)) return r;
            var inv_tcp = SurfaceRegistration.InvRigid(to_arr4(tools[current_model_instrument].matrix_tcp));
            foreach (var p in surf_pts_marker) r.Add(SurfaceRegistration.Apply(inv_tcp, p));
            return r;
        }

        /// <summary>
        /// посчитать поправку регистрации по собранным точкам (не применяет её - см. surf_apply).
        /// Точки и результат пишутся в файл surf_points_*.txt для разбора.
        /// </summary>
        public SurfaceRegistration.Result surf_refine()
        {
            var res = new SurfaceRegistration.Result();
            if (!registration_done) { res.error = "сначала зарегистрируйте модель (маркер на КТ)"; return res; }
            if (surf == null)
            {
                var m = surf_build();
                if (surf == null) { res.error = m; return res; }
            }
            var pts = surf_points_model();
            res = surf.Refine(pts, surf_tip_radius);
            surf_last = res;
            try
            {
                var sb = new System.Text.StringBuilder();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                sb.AppendLine("# точки кончика в системе маркера КТ (x y z, мм); tip_radius " + surf_tip_radius.ToString(inv) + "; threshold " + surf_threshold);
                sb.AppendLine("# matrix_tcp (модель -> маркер):");
                var T = to_arr4(tools[current_model_instrument].matrix_tcp);
                for (int i = 0; i < 4; i++) sb.AppendLine("# " + T[i, 0].ToString(inv) + " " + T[i, 1].ToString(inv) + " " + T[i, 2].ToString(inv) + " " + T[i, 3].ToString(inv));
                sb.AppendLine("# " + res.ToString().Replace("\n", " | "));
                foreach (var p in surf_pts_marker) sb.AppendLine(p[0].ToString(inv) + " " + p[1].ToString(inv) + " " + p[2].ToString(inv));
                System.IO.File.WriteAllText("surf_points_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt", sb.ToString());
            }
            catch (Exception e) { Console.WriteLine("surf_refine: точки не сохранены: " + e.Message); }
            return res;
        }

        /// <summary>применить поправку C к регистрации: matrix_tcp' = matrix_tcp * inv(C) (старая - в стек отмены)</summary>
        public bool surf_apply(SurfaceRegistration.Result res)
        {
            if (res == null || res.error != null || res.C == null || !surf_tool_ok(current_model_instrument)) return false;
            var mt = tools[current_model_instrument];
            surf_undo.Push(mt.matrix_tcp.Clone());
            mt.matrix_tcp = to_matr4(SurfaceRegistration.Mul(to_arr4(mt.matrix_tcp), SurfaceRegistration.InvRigid(res.C)));
            update_matrix_model_to_camera1();
            update_ms_targets();
            update_ms_model();
            surf_status = "поправка применена: сдвиг " + res.shift_mm.ToString("0.00") + " мм, поворот " + res.rot_deg.ToString("0.00") + " град";
            Console.WriteLine("surf: " + surf_status);
            return true;
        }

        public bool surf_undo_last()
        {
            if (surf_undo.Count == 0 || !surf_tool_ok(current_model_instrument)) return false;
            tools[current_model_instrument].matrix_tcp = surf_undo.Pop();
            update_matrix_model_to_camera1();
            update_ms_targets();
            update_ms_model();
            surf_status = "поправка отменена";
            return true;
        }

        public int surf_undo_count => surf_undo.Count;

        /// <summary>СКО собранных точек до поверхности по текущей регистрации (для проверки после применения)</summary>
        public string surf_check()
        {
            if (surf == null) return "нет поверхности";
            if (surf_pts_marker.Count == 0) return "нет точек";
            var r = surf.Residuals(surf_points_model(), SurfaceRegistration.Eye(), surf_tip_radius, 10);
            double s = 0; int n = 0; double mx = 0;
            foreach (var v in r) if (!double.IsNaN(v)) { s += v * v; n++; mx = Math.Max(mx, Math.Abs(v)); }
            if (n == 0) return "точки дальше 10 мм от поверхности";
            return "точек у поверхности " + n + " из " + r.Length + ", СКО " + Math.Sqrt(s / n).ToString("0.00") + " мм, макс " + mx.ToString("0.00") + " мм";
        }

        /// <summary>калибровка кончика по собранным позам: кончик пишется в matrix_tcp указателя (только сдвиг) и в файл</summary>
        public string surf_pivot_finish()
        {
            surf_pivot_collecting = false;
            if (!surf_tool_ok(surf_pointer_tool)) return "нет указателя";
            if (surf_pivot_frames.Count < 50) return "мало поз: " + surf_pivot_frames.Count + " (нужно больше 50: наклоняйте указатель во все стороны)";
            bool ok = SurfaceRegistration.Pivot(surf_pivot_frames, out var tip, out var piv, out var rms);
            if (tip == null) return "калибровка не удалась";
            // отбросить худшие 10% поз (смазанные кадры) и пересчитать
            var errs = new List<KeyValuePair<double, double[,]>>();
            foreach (var M in surf_pivot_frames)
            {
                var q = SurfaceRegistration.Apply(M, tip);
                errs.Add(new KeyValuePair<double, double[,]>(Math.Sqrt((q[0] - piv[0]) * (q[0] - piv[0]) + (q[1] - piv[1]) * (q[1] - piv[1]) + (q[2] - piv[2]) * (q[2] - piv[2])), M));
            }
            errs.Sort((a, b) => a.Key.CompareTo(b.Key));
            var good = new List<double[,]>();
            for (int i = 0; i < errs.Count * 9 / 10; i++) good.Add(errs[i].Value);
            ok = SurfaceRegistration.Pivot(good, out tip, out piv, out rms);
            if (tip == null) return "калибровка не удалась";
            set_pointer_tip(tip);
            try
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                System.IO.File.WriteAllText(surf_tip_file, tip[0].ToString(inv) + " " + tip[1].ToString(inv) + " " + tip[2].ToString(inv) + " " + rms.ToString(inv));
            }
            catch (Exception e) { Console.WriteLine("кончик не сохранён: " + e.Message); }
            var msg = "кончик (система маркера): " + tip[0].ToString("0.00") + "; " + tip[1].ToString("0.00") + "; " + tip[2].ToString("0.00") +
                      " мм, длина " + Math.Sqrt(tip[0] * tip[0] + tip[1] * tip[1] + tip[2] * tip[2]).ToString("0.0") +
                      " мм; разброс " + rms.ToString("0.00") + " мм по " + good.Count + " позам";
            if (!ok) msg += "\nВНИМАНИЕ: мало наклонов - наклоняйте указатель сильнее и в разные стороны";
            if (rms > 0.5) msg += "\nВНИМАНИЕ: большой разброс - кончик выскальзывал из лунки или маркер виден плохо";
            return msg;
        }

        public void set_pointer_tip(double[] tip)
        {
            if (!surf_tool_ok(surf_pointer_tool) || tip == null) return;
            tools[surf_pointer_tool].matrix_tcp = new Matrix<double>(new double[,] {
                { 1, 0, 0, tip[0] }, { 0, 1, 0, tip[1] }, { 0, 0, 1, tip[2] }, { 0, 0, 0, 1 } });
        }

        /// <summary>загрузить кончик указателя из surf_tip_file; false - файла нет</summary>
        public bool load_pointer_tip()
        {
            try
            {
                if (!System.IO.File.Exists(surf_tip_file)) return false;
                var w = System.IO.File.ReadAllText(surf_tip_file).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (w.Length < 3) return false;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                set_pointer_tip(new[] { double.Parse(w[0], inv), double.Parse(w[1], inv), double.Parse(w[2], inv) });
                Console.WriteLine("кончик указателя загружен из " + surf_tip_file);
                return true;
            }
            catch (Exception e) { Console.WriteLine("кончик указателя не загружен: " + e.Message); return false; }
        }

        public string surf_status_text()
        {
            var sb = new System.Text.StringBuilder();
            bool pv = surf_tool_ok(surf_pointer_tool) && tools[surf_pointer_tool].visible;
            bool mv = surf_tool_ok(current_model_instrument) && tools[current_model_instrument].visible;
            sb.Append("указатель: " + (pv ? "виден" : "НЕ виден") + ", маркер КТ: " + (mv ? "виден" : "НЕ виден"));
            if (!registration_done) sb.Append(", регистрации нет");
            sb.Append("\nточек: " + surf_pts_marker.Count + (surf_collecting ? " (идёт сбор)" : ""));
            if (surf_pivot_collecting) sb.Append("\nкалибровка кончика: поз " + surf_pivot_frames.Count);
            if (surf == null) sb.Append("\nповерхность КТ не построена");
            else if (!double.IsNaN(surf_live_dist)) sb.Append("\nкончик до поверхности КТ: " + surf_live_dist.ToString("+0.0;-0.0") + " мм");
            if (!string.IsNullOrEmpty(surf_status)) sb.Append("\n" + surf_status);
            return sb.ToString();
        }

        /// <summary>
        /// Каждый кадр NavigSysVision: база робота в системе камер по маркеру на фланце
        ///   base_in_world = marker_in_world * flange_in_marker * inv(flange_in_base(q на момент кадра)).
        /// Обновлённая база пишется в robot.M_base_in_world, дальше её используют target_in_robot_base и отрисовка робота.
        /// </summary>
        public void update_live_base()
        {
            if (!live_base_active || robot == null) return;
            if (live_base.FkDeg == null) live_base.FkDeg = q => to_arr4(robot.flange_in_base_deg(q));
            if (live_base.FlangeInMarker == null && robot.M_flange_in_marker != null) live_base.FlangeInMarker = to_arr4(robot.M_flange_in_marker);
            if (live_fake_q != null) live_base.AddRobotPose(System.Diagnostics.Stopwatch.GetTimestamp(), live_fake_q);

            var rt = tools[robot_marker_tool];
            if (!rt.visible) { live_base.Status = "маркер на фланце не виден"; return; }
            if (rt.ext_frame == live_last_frame) return;   // новый кадр ещё не пришёл
            // маркер пациента и маркер на фланце должны быть из одного кадра камер, иначе вибрация не сократится
            if (current_model_instrument >= 0 && current_model_instrument < tools.Length && current_model_instrument != robot_marker_tool)
            {
                var mt = tools[current_model_instrument];
                if (mt.visible && mt.ext_frame != rt.ext_frame) { live_base.Status = "маркеры из разных кадров - кадр пропущен"; return; }
            }
            live_last_frame = rt.ext_frame;

            var M = to_arr4(rt.matrix_frame);
            if (live_base.RecordFrame(M, rt.ext_ticks))
            {
                var L = live_base.EstimateLatency(0, 150, 5, out var rep);
                live_latency_report = rep;
                Console.WriteLine("живая база, оценка задержки камер:\n" + rep);
                if (!double.IsNaN(L)) Console.WriteLine("чтобы применить: задержка = " + L + " мс");
            }
            if (live_base.Update(M, rt.ext_ticks))
            {
                var B = to_matr4(live_base.Base);
                robot.M_base_in_world = B;
                robot.M_world_in_base = UtilOpenCV.inv(B);
            }
        }

        /// <summary>строка состояния живой базы для интерфейса</summary>
        public string live_base_status()
        {
            if (live_base == null) return "";
            if (robot_marker_tool < 0) return "Живая база: не задан маркер на фланце (robot_marker_tool)";
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            var s = "Живая база: " + (live_base.Enabled ? live_base.Status : "выключена (база постоянная из hand-eye)") + "\n";
            s += "поз робота/с: " + live_base.PoseRateHz(now) + "; задержка камер " + live_base.LatencyMs + " мс; X (фланец в маркере) " + (live_base.FlangeInMarker == null ? "НЕТ" : "есть") + "\n";
            var B = live_base.Base;
            if (B != null)
            {
                double age = LiveRobotBase.TicksToMs(now - live_base.BaseTicks);
                s += "база: " + Math.Round(B[0, 3], 1) + "; " + Math.Round(B[1, 3], 1) + "; " + Math.Round(B[2, 3], 1) + " мм, возраст " + Math.Round(age) + " мс" + (live_base.IsFresh(now) ? "" : " - УСТАРЕЛА");
                if (robot?.M_base_in_world_static != null)
                {
                    var S = to_arr4(robot.M_base_in_world_static);
                    s += "; от hand-eye: " + Math.Round(LiveRobotBase.DistMm(B, S), 2) + " мм, " + Math.Round(LiveRobotBase.AngRad(B, S) * 180 / Math.PI, 3) + " град";
                }
                s += "\n";
            }
            s += "обновлений " + live_base.Accepted + ", удержано (движение) " + live_base.HeldMoving + ", нет позы робота " + live_base.HeldNoPose + ", отброшено скачков " + live_base.Rejected + ", перестановок стойки " + live_base.Relocated;
            if (live_base.Recording) s += "\nидёт запись для оценки задержки...";
            return s;
        }

        // ================= цели в системе робота =================
        /// <summary>
        /// поза цели в базе робота:  база <- камера <- маркер <- модель КТ <- цель
        ///   M_target_in_base = inv(M_base_in_world) * matrix_frame(маркер в камере) * matrix_tcp(модель в маркере) * M_self(цель в модели)
        /// (matrix_model_to_camera1 = matrix_frame * matrix_tcp). null - если нет регистрации или маркер не виден.
        /// </summary>
        public Matrix<double> target_in_robot_base(NavigTarget t)
        {
            if (!registration_done || robot == null || robot.M_base_in_world == null) return null;
            if (tools == null || current_model_instrument < 0 || current_model_instrument >= tools.Length || !tools[current_model_instrument].visible) return null;
            var M_base = robot.M_base_in_world;
            if (live_base_active)
            {
                // живая база устарела (маркер на фланце не виден, робот быстро едет, скачок не подтверждён):
                // по умолчанию цель не выдаём - при слежении робот держит последнюю цель, план не считается
                if (!live_base.IsFresh(System.Diagnostics.Stopwatch.GetTimestamp()))
                {
                    if (!live_base_fallback_static || robot.M_base_in_world_static == null) return null;
                    M_base = robot.M_base_in_world_static;
                }
            }
            return UtilOpenCV.inv(M_base) * matrix_model_to_camera1 * t.M_self;
        }

        /// <summary>вывести в консоль все цели в базе робота: точка входа, точка дна и направление, мм</summary>
        public void print_targets_in_robot_base()
        {
            if (targets == null) return;
            foreach (var t in targets)
            {
                if (t.name != null && t.name.StartsWith(axis_marker_prefix)) continue;
                var M = target_in_robot_base(t);
                if (M == null) { Console.WriteLine(t.name + ": нет позы (регистрация / маркер не виден / нет hand-eye)"); continue; }
                var p0 = new Point3d_GL(M[0, 3], M[1, 3], M[2, 3]);
                var dz = new Point3d_GL(M[0, 2], M[1, 2], M[2, 2]);
                var p1 = M * new Point3d_GL(0, 0, t.l);
                Console.WriteLine(t.name + ": вход " + p0 + "; дно " + p1 + "; ось " + dz);
            }
        }

        public static Mat get_aruco_info(Mat image, ref System.Drawing.PointF[][] points)
        {
            var dictionary = new Dictionary(Dictionary.PredefinedDictionaryName.Dict4X4_50);
            var detectorParams = DetectorParameters.GetDefault();
            detectorParams.CornerRefinementMethod = DetectorParameters.RefinementMethod.Contour;
            detectorParams.CornerRefinementMaxIterations = 30;
            detectorParams.CornerRefinementMinAccuracy = 0.1;
            Mat gray = new Mat();
            CvInvoke.CvtColor(image, gray, ColorConversion.Rgb2Gray);
            var corners = new VectorOfVectorOfPointF();
            var ids = new VectorOfInt();
            var rejectedPoints = new VectorOfVectorOfPointF();
            if (gray.IsEmpty) return null;
            ArucoInvoke.DetectMarkers(gray, dictionary, corners, ids, detectorParams, rejectedPoints);
            List<System.Drawing.PointF[]> cornersList = corners.ToArrayOfArray().ToList();
            List<System.Drawing.PointF[]> cornersList_2 = new List<System.Drawing.PointF[]>();
            foreach (var markerCorners in cornersList)
            {
                VectorOfPointF vec = new VectorOfPointF(markerCorners);
                CvInvoke.CornerSubPix(gray, vec, new System.Drawing.Size(3, 3), new System.Drawing.Size(-1, -1), new MCvTermCriteria(30, 0.01));
                cornersList_2.Add(vec.ToArray());
            }
            corners = new VectorOfVectorOfPointF(cornersList_2.ToArray());// cornersList.ToArray();
            if (ids.Size > 0)
            {
                // Отрисовка границ и ID маркеров на изображении
                /*ArucoInvoke.DrawDetectedMarkers(image, corners, ids, new Bgr(Color.Green).MCvScalar);
                CvInvoke.Imshow("asd", image);
                CvInvoke.WaitKey();*/
                for (int i = 0; i < ids.Size; i++)
                {
                    int id = ids[i];
                    System.Drawing.PointF[] cornersArray = corners[i].ToArray();
                    if (points.Length > id)
                    {
                        points[id] = new System.Drawing.PointF[cornersArray.Length];
                        for (int j = 0; j < cornersArray.Length; j++)
                        {
                            points[id][j] = new System.Drawing.PointF(cornersArray[j].X, cornersArray[j].Y);
                            var color = new MCvScalar(128, 128, 128);//bgr
                            /*if(j == 0) color = new MCvScalar(0,255,0);
                            if (j == 1) color = new MCvScalar(0, 0, 0);
                            if (j == 2) color = new MCvScalar(0, 0, 255);
                            if (j == 3) color = new MCvScalar(128, 128, 128);
                            CvInvoke.DrawMarker(image, new System.Drawing.Point((int) cornersArray[j].X, (int)cornersArray[j].Y), color, MarkerTypes.Cross, 3);*/
                        }
                    }
                    //Console.WriteLine("----------");
                }


            }
            else
            {
            }


            return image;
        }





        static public Matrix<double> set_prop_pos_robot(Matrix<double> start_M_marker_in_world, Matrix<double> start_M_flange_in_base, Matrix<double> prop_M_flange_in_marker)
        {
            var prop_M_marker_in_flange = UtilOpenCV.inv(prop_M_flange_in_marker);
            var start_M_base_in_flange = UtilOpenCV.inv(start_M_flange_in_base);
            var prop_M_base_in_world = start_M_marker_in_world * prop_M_flange_in_marker * start_M_base_in_flange;
            return prop_M_base_in_world;

        }

        public void handeye_calibr_navig_frames_old(Frame[] frames, int ind_tool)//, Matrix<double> prop_M_flange_in_marker)
        {
            Matrix<double>[] real_Ms_marker_in_world = new Matrix<double>[frames.Length];
            Matrix<double>[] prop_Ms_flange_in_base = new Matrix<double>[frames.Length];
            Matrix<double> prev_cam_matr = UtilMatr.eye_matr(4);
            Matrix<double> prev_robot_matr = UtilMatr.eye_matr(4);
            for (int i = 0; i < frames.Length; i++)
            {
                //ar mat1 = frames[i].im.Clone();
                var p2d_1 = navigation_processing_get_points2d_3cam(ref frames[i].im, 0);
                var p2d_2 = navigation_processing_get_points2d_3cam(ref frames[i].im_sec, 1);
                var p2d_3 = navigation_processing_get_points2d_3cam(ref frames[i].im_third, 2);

                /*CvInvoke.Imshow("p2d_1", frames[i].im);
                CvInvoke.Imshow("p2d_2", frames[i].im_sec);
                CvInvoke.Imshow("p2d_3", frames[i].im_third);
                CvInvoke.WaitKey();*/

                var ps3d = navigation_processing_get_points3d_3cam(p2d_1, p2d_2, p2d_3, frames[i].im, frames[i].im_sec, frames[i].im_third);
                navigation_processing_get_scene(ps3d, false);
                //tools[ind_tool].get_frame(ps3d);
                //ps_calib.Add(ps3d);
                real_Ms_marker_in_world[i] = tools[ind_tool].matrix_frame.Clone();
                prop_Ms_flange_in_base[i] = new RobotFrame(new Pose(frames[i].name, false, ','), robot.robotType).getMatrix();

                //prin.t("real_Ms_marker_in_world[i]");
                //prin.t(real_Ms_marker_in_world[i]);
                //prin.t("prop_Ms_flange_in_base[i]");
                //prin.t(prop_Ms_flange_in_base[i]);
                //Console.WriteLine("______________");



                var delt_cam_matr = UtilOpenCV.inv(prev_cam_matr) * real_Ms_marker_in_world[i];
                var delt_robot_matr = UtilOpenCV.inv(prev_robot_matr) * prop_Ms_flange_in_base[i];

                prev_cam_matr = real_Ms_marker_in_world[i].Clone();
                prev_robot_matr = prop_Ms_flange_in_base[i].Clone();

                Console.WriteLine(dist_matrix(delt_cam_matr) + " " + dist_matrix(delt_robot_matr));
                /*prin.t("delt_cam_matr");
                prin.t(delt_cam_matr);
                prin.t("delt_robot_matr");
                prin.t(delt_robot_matr);
                Console.WriteLine("______________");*/
            }
            handeye_calibr(real_Ms_marker_in_world, prop_Ms_flange_in_base);
        }


        /// <returns>[0] - фланец в системе маркера, [1] - база робота в системе камер, [2] - результат Park; null при ошибке</returns>
        public Matrix<double>[] handeye_calibr_navig_frames(Matrix<double>[] frames, string[] poses)//, Matrix<double> prop_M_flange_in_marker)
        {
            Matrix<double>[] real_Ms_marker_in_world = new Matrix<double>[frames.Length];
            Matrix<double>[] prop_Ms_flange_in_base = new Matrix<double>[frames.Length];
            Matrix<double> prev_cam_matr = UtilMatr.eye_matr(4);
            Matrix<double> prev_robot_matr = UtilMatr.eye_matr(4);
            for (int i = 0; i < frames.Length; i++)
            {
                real_Ms_marker_in_world[i] = frames[i].Clone();
                var qs = NavigRobotClient.parse_pose(poses[i]);
                if (qs == null) { Console.WriteLine("pose parse error: " + poses[i]); return null; }
                prop_Ms_flange_in_base[i] = new RobotFrame(new Pose(qs, false), robot.robotType).getMatrix();

                var delt_cam_matr = UtilOpenCV.inv(prev_cam_matr) * real_Ms_marker_in_world[i];
                var delt_robot_matr = UtilOpenCV.inv(prev_robot_matr) * prop_Ms_flange_in_base[i];

                prev_cam_matr = real_Ms_marker_in_world[i].Clone();
                prev_robot_matr = prop_Ms_flange_in_base[i].Clone();

                Console.WriteLine(dist_matrix(delt_cam_matr) + " " + dist_matrix(delt_robot_matr));

            }


            return handeye_calibr(real_Ms_marker_in_world, prop_Ms_flange_in_base);
        }

        static public double dist_matrixes(Matrix<double> m1, Matrix<double> m2)
        {
            var p1 = new Point3d_GL(m1[0, 3], m1[1, 3], m1[2, 3]);
            var p2 = new Point3d_GL(m2[0, 3], m2[1, 3], m2[2, 3]);

            return Math.Round((p2 - p1).magnitude(), 3);
        }
        static public double dist_matrix(Matrix<double> m1)
        {
            var p1 = new Point3d_GL(m1[0, 3], m1[1, 3], m1[2, 3]);

            return Math.Round((p1).magnitude(), 3);
        }
        public Matrix<double>[] handeye_calibr(Matrix<double>[] real_Ms_marker_in_world, Matrix<double>[] prop_Ms_flange_in_base)
        {

            var prop_Ms_base_in_flange = new Matrix<double>[real_Ms_marker_in_world.Length];
            for (int i = 0; i < real_Ms_marker_in_world.Length; i++)
            {
                prop_Ms_base_in_flange[i] = UtilOpenCV.inv(prop_Ms_flange_in_base[i]);
            }

            var real_M_flange_in_marker = StereoCamera.calibrate_stereo_rob_handeye_navig(prop_Ms_base_in_flange, real_Ms_marker_in_world, null);
            prin.t("fr_marker_in_flange_inv");

            return real_M_flange_in_marker;
            // prin.t(new RobotFrame(real_M_flange_in_marker).ToString());
        }
        static public Matrix<double>[] gen_frames(Matrix<double> start_frame, double xyz_delt, double abc_delt, int count_one_axis = 5)
        {
            var fr_p = new RobotFrame(start_frame);

            var matrixes_gen = new List<Matrix<double>>();
            var xyz_delt_cur = -xyz_delt;
            var xyz_incr = 2 * xyz_delt / count_one_axis;

            xyz_delt_cur = -xyz_delt;
            xyz_incr = 2 * xyz_delt / count_one_axis;
            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.X += xyz_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                xyz_delt_cur += xyz_incr;
            }

            xyz_delt_cur = -xyz_delt;
            xyz_incr = 2 * xyz_delt / count_one_axis;
            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.Y += xyz_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                xyz_delt_cur += xyz_incr;
            }

            xyz_delt_cur = -xyz_delt;
            xyz_incr = 2 * xyz_delt / count_one_axis;
            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.Z += xyz_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                xyz_delt_cur += xyz_incr;
            }

            var abc_delt_cur = -abc_delt;
            var abc_incr = 2 * abc_delt / count_one_axis;

            abc_delt_cur = -abc_delt;
            abc_incr = 2 * abc_delt / count_one_axis;
            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.A += abc_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                abc_delt_cur += abc_incr;
            }

            abc_delt_cur = -abc_delt;
            abc_incr = 2 * abc_delt / count_one_axis;
            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.B += abc_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                abc_delt_cur += abc_incr;
            }

            abc_delt_cur = -abc_delt;
            abc_incr = 2 * abc_delt / count_one_axis;
            for (int i = 0; i < count_one_axis; i++)
            {
                var fp_gen = fr_p.Clone();
                fp_gen.C += abc_delt_cur;
                matrixes_gen.Add(fp_gen.getMatrix());
                abc_delt_cur += abc_incr;
            }

            return matrixes_gen.ToArray();
        }




        public void init_draw_navig_systems(GraphicGL graphic, SceneType cur_scene)
        {
            var cam_model_path = @"models\nav\cam.stl";
            var cam1_model = graphic.add_buff_gl(new Model3d(cam_model_path), PrimitiveType.Triangles, "cam1");
            graphic.buffersGl.setMatrobj(cam1_model, 0, Matrix4x4f.RotatedY(90)); //navig_system.stereo.stereoCamera.cameraCVs[0].matrixCS


            models_name.Add(cam1_model);
            //------------------------------------------------------------------------------------------------------------------------
            for (int i = 0; i < tools.Length; i++) tools[i].init_draw_model_3d(graphic, cur_scene);
            for (int i = 0; i < targets.Count; i++) targets[i].init_draw_model_3d(graphic, cur_scene);
            robot.init_draw_model_3d(graphic, cur_scene);
            model.init_draw_model_3d(graphic, cur_scene);

        }
        List<string> models_name = new List<string>();
        public void draw_model_3d(GraphicGL graphic, SceneType cur_scene, bool visible)
        {
            for (int i = 0; i < models_name.Count; i++)
            {
                graphic.buffersGl.setVisibleobj(models_name[i], visible);
            }
        }



        public void draw_navig_systems(GraphicGL graphic)
        {
            for (int i = 0; i < tools.Length; i++) tools[i].draw_model_3d(graphic, sceneType, tools_vision);
            for (int i = 0; i < targets.Count; i++) targets[i].draw_model_3d(graphic, sceneType, targets_vision);
            robot.draw_model_3d(graphic, sceneType, robot_vision);
            model.draw_model_3d(graphic, sceneType, model_vision);
            draw_model_3d(graphic, sceneType, camera_vision);
            draw_work_zone(graphic, sceneType);
        }

        // ---------------- рабочая зона навигационной системы ----------------
        /// <summary>границы рабочей зоны по глубине вдоль оси камеры 1, мм</summary>
        public double zone_near_mm = 300, zone_far_mm = 1200;
        /// <summary>число сечений зоны при отрисовке</summary>
        public int zone_slices = 6;
        /// <summary>показывать рабочую зону (область, которую видят все камеры)</summary>
        public bool zone_vision = true;
        string zone_name;
        double zone_built_near = -1, zone_built_far = -1;

        /// <summary>
        /// файл стереокалибровки NavigSysVision (save_stereo: матрица, дисторсия, размер кадра для камер 1 и 2,
        /// затем R - камера 2 -> камера 1). Мир навигации - система камеры 1. Скопируйте файл из папки
        /// NavigSysVision рядом с программой (имя - как stereo_file в NavigVision).
        /// </summary>
        public string zone_stereo_file = "stereo_cam_cal281126_1.txt";
        class ZoneCam { public double[][] P; public double w, h; }
        List<ZoneCam> zone_cams;
        Matrix<double> zone_SC0, zone_CS0;       // мир -> камера 1 и обратно
        bool zone_warned;

        /// <summary>проекция (u*s, v*s, s) = K * T * (x, y, z, 1), T - мир -> камера</summary>
        static ZoneCam zone_cam(Matrix<double> K, Matrix<double> T, System.Drawing.Size sz)
        {
            var c = new ZoneCam { w = sz.Width, h = sz.Height, P = new double[3][] };
            for (int r = 0; r < 3; r++)
            {
                c.P[r] = new double[4];
                for (int col = 0; col < 4; col++)
                {
                    double v = 0;
                    for (int j = 0; j < 3; j++) v += K[r, j] * T[j, col];
                    c.P[r][col] = v;
                }
            }
            return c;
        }

        /// <summary>камеры для рабочей зоны: из файла стереокалибровки NavigSysVision, иначе из stereo этой программы</summary>
        bool zone_load_cams()
        {
            if (zone_cams != null) return true;
            var cams = new List<ZoneCam>();
            if (System.IO.File.Exists(zone_stereo_file))
            {
                object[] s = null;
                try { s = Settings_loader.load_data(zone_stereo_file); }
                catch (Exception ex) { Console.WriteLine("рабочая зона: ошибка чтения " + zone_stereo_file + ": " + ex.Message); }
                if (s != null && s.Length >= 7 && s[0] is Matrix<double> && s[2] is System.Drawing.Size
                    && s[3] is Matrix<double> && s[5] is System.Drawing.Size && s[6] is Matrix<double>)
                {
                    var eye = UtilMatr.eye_matr(4);
                    var R = (Matrix<double>)s[6];                      // камера 2 -> камера 1
                    cams.Add(zone_cam((Matrix<double>)s[0], eye, (System.Drawing.Size)s[2]));
                    cams.Add(zone_cam((Matrix<double>)s[3], UtilOpenCV.inv(R), (System.Drawing.Size)s[5]));
                    zone_SC0 = eye; zone_CS0 = eye;
                    Console.WriteLine("рабочая зона: камеры из " + zone_stereo_file);
                }
                else if (s != null) Console.WriteLine("рабочая зона: неверный формат " + zone_stereo_file);
            }
            var sc = stereo?.stereoCamera;
            if (cams.Count == 0 && sc?.cameraCVs != null && sc.cameraCVs[0]?.matrixSC != null)
            {
                var SC0 = sc.cameraCVs[0].matrixSC;
                for (int k = 0; k < sc.cameraCVs.Length && k < 3; k++)
                {
                    var cam = sc.cameraCVs[k];
                    var K = cam?.cameramatrix_opt ?? cam?.cameramatrix;
                    if (K == null || cam.image_size.Width <= 0) continue;
                    Matrix<double> T = SC0;
                    if (k == 1) { if (sc.R_inv == null) continue; T = sc.R_inv * SC0; }
                    if (k == 2) { if (sc.R2_inv == null) continue; T = sc.R2_inv * SC0; }
                    cams.Add(zone_cam(K, T, cam.image_size));
                }
                zone_SC0 = SC0; zone_CS0 = sc.cameraCVs[0].matrixCS;
            }
            if (cams.Count == 0 || zone_SC0 == null || zone_CS0 == null)
            {
                if (!zone_warned)
                    Console.WriteLine("рабочая зона: нет калибровки камер - положите " + zone_stereo_file +
                        " (из папки NavigSysVision) рядом с программой");
                zone_warned = true;
                return false;
            }
            zone_cams = cams;
            return true;
        }

        /// <summary>точка мира навигации (мм) видна всеми камерами и лежит в пределах глубины зоны</summary>
        public bool in_work_zone(Point3d_GL p)
        {
            if (!zone_load_cams()) return false;
            var SC0 = zone_SC0;
            double z0 = SC0[2, 0] * p.x + SC0[2, 1] * p.y + SC0[2, 2] * p.z + SC0[2, 3];
            if (z0 < zone_near_mm || z0 > zone_far_mm) return false;
            foreach (var c in zone_cams)
            {
                var P = c.P;
                double us = P[0][0] * p.x + P[0][1] * p.y + P[0][2] * p.z + P[0][3];
                double vs = P[1][0] * p.x + P[1][1] * p.y + P[1][2] * p.z + P[1][3];
                double s = P[2][0] * p.x + P[2][1] * p.y + P[2][2] * p.z + P[2][3];
                if (s <= 1e-9) return false;
                double u = us / s, v = vs / s;
                if (u < 0 || u > c.w || v < 0 || v > c.h) return false;
            }
            return true;
        }

        /// <summary>отсечение выпуклого многоугольника полуплоскостью f(p) = a*(x,y,z,1) >= 0</summary>
        static List<double[]> zone_clip(List<double[]> poly, double[] a)
        {
            var res = new List<double[]>();
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                var p = poly[i];
                var q = poly[(i + 1) % n];
                double fp = a[0] * p[0] + a[1] * p[1] + a[2] * p[2] + a[3];
                double fq = a[0] * q[0] + a[1] * q[1] + a[2] * q[2] + a[3];
                if (fp >= 0) res.Add(p);
                if ((fp >= 0) != (fq >= 0))
                {
                    double t = fp / (fp - fq);
                    res.Add(new double[] { p[0] + (q[0] - p[0]) * t, p[1] + (q[1] - p[1]) * t, p[2] + (q[2] - p[2]) * t });
                }
            }
            return res;
        }

        /// <summary>сечения рабочей зоны плоскостями, перпендикулярными оси камеры 1 (точки в мире навигации)</summary>
        public List<List<double[]>> work_zone_slices()
        {
            if (!zone_load_cams()) return null;
            var CS0 = zone_CS0;
            // полуплоскости всех камер: 0 <= u <= w, 0 <= v <= h, точка перед камерой
            var planes = new List<double[]>();
            foreach (var c in zone_cams)
            {
                var P = c.P;
                var a = new double[4];
                for (int i = 0; i < 4; i++) a[i] = P[0][i];
                planes.Add(a);
                a = new double[4]; for (int i = 0; i < 4; i++) a[i] = c.w * P[2][i] - P[0][i]; planes.Add(a);
                a = new double[4]; for (int i = 0; i < 4; i++) a[i] = P[1][i]; planes.Add(a);
                a = new double[4]; for (int i = 0; i < 4; i++) a[i] = c.h * P[2][i] - P[1][i]; planes.Add(a);
                a = new double[4]; for (int i = 0; i < 4; i++) a[i] = P[2][i]; a[3] -= 1e-6; planes.Add(a);
            }
            var slices = new List<List<double[]>>();
            int n = Math.Max(2, zone_slices);
            for (int i = 0; i < n; i++)
            {
                double z = zone_near_mm + (zone_far_mm - zone_near_mm) * i / (n - 1);
                // большой квадрат на плоскости глубины z камеры 1 -> мир
                var poly = new List<double[]>();
                foreach (var xy in new[] { new[] { -1.0, -1.0 }, new[] { 1.0, -1.0 }, new[] { 1.0, 1.0 }, new[] { -1.0, 1.0 } })
                {
                    double x = xy[0] * 3 * z, y = xy[1] * 3 * z;
                    poly.Add(new double[] {
                        CS0[0, 0] * x + CS0[0, 1] * y + CS0[0, 2] * z + CS0[0, 3],
                        CS0[1, 0] * x + CS0[1, 1] * y + CS0[1, 2] * z + CS0[1, 3],
                        CS0[2, 0] * x + CS0[2, 1] * y + CS0[2, 2] * z + CS0[2, 3] });
                }
                foreach (var pl in planes)
                {
                    poly = zone_clip(poly, pl);
                    if (poly.Count < 3) break;
                }
                slices.Add(poly.Count >= 3 ? poly : new List<double[]>());
            }
            return slices;
        }

        void draw_work_zone(GraphicGL graphic, SceneType cur_scene)
        {
            if (graphic == null) return;
            if (zone_name == null || zone_built_near != zone_near_mm || zone_built_far != zone_far_mm)
            {
                var slices = work_zone_slices();
                if (slices == null) return;                     // калибровка камер ещё не загружена
                var lines = new List<Point3d_GL>();
                Func<double[], Point3d_GL> P3 = pv => new Point3d_GL(pv[0], pv[1], pv[2]);
                for (int s = 0; s < slices.Count; s++)
                {
                    var poly = slices[s];
                    for (int i = 0; i < poly.Count; i++)
                    {
                        lines.Add(P3(poly[i]));
                        lines.Add(P3(poly[(i + 1) % poly.Count]));
                    }
                    // рёбра к следующему сечению: каждая вершина - к ближайшей по направлению от центра
                    if (s + 1 < slices.Count && poly.Count >= 3 && slices[s + 1].Count >= 3)
                    {
                        var nxt = slices[s + 1];
                        var c0 = zone_center(poly); var c1 = zone_center(nxt);
                        foreach (var v in poly)
                        {
                            double[] d = { v[0] - c0[0], v[1] - c0[1], v[2] - c0[2] };
                            double best = double.MinValue; double[] bv = null;
                            foreach (var u in nxt)
                            {
                                double[] e = { u[0] - c1[0], u[1] - c1[1], u[2] - c1[2] };
                                double cs = (d[0] * e[0] + d[1] * e[1] + d[2] * e[2]) /
                                    (Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]) * Math.Sqrt(e[0] * e[0] + e[1] * e[1] + e[2] * e[2]) + 1e-9);
                                if (cs > best) { best = cs; bv = u; }
                            }
                            if (bv != null) { lines.Add(P3(v)); lines.Add(P3(bv)); }
                        }
                    }
                }
                if (lines.Count < 2) { Console.WriteLine("рабочая зона: камеры не видят общей области в пределах глубины"); zone_built_near = zone_near_mm; zone_built_far = zone_far_mm; return; }
                zone_name = graphic.addLineMesh(lines.ToArray(), new Color3d_GL(0.1f, 0.75f, 0.3f), "navig_work_zone", false);
                zone_built_near = zone_near_mm; zone_built_far = zone_far_mm;
                var mid = slices[slices.Count / 2];
                if (mid.Count >= 3)
                    Console.WriteLine("рабочая зона навигации: глубина " + zone_near_mm + ".." + zone_far_mm + " мм, сечение на " +
                        Math.Round(zone_near_mm + (zone_far_mm - zone_near_mm) * (slices.Count / 2) / (double)(slices.Count - 1)) +
                        " мм - " + Math.Round(zone_extent(mid)) + " мм в поперечнике");
            }
            if (zone_name == null) return;
            // в сцене модели всё рисуется в базе робота, в сцене камер - в мире навигации
            var M = cur_scene == SceneType.camera1 || robot?.M_base_in_world == null
                ? UtilMatr.eye_matr(4) : UtilOpenCV.inv(robot.M_base_in_world);
            graphic.buffersGl.setMatrobj(zone_name, 0, UtilMatr.to_matrix(M));
            graphic.buffersGl.setVisibleobj(zone_name, zone_vision);
        }

        static double[] zone_center(List<double[]> poly)
        {
            var c = new double[3];
            foreach (var v in poly) for (int i = 0; i < 3; i++) c[i] += v[i] / poly.Count;
            return c;
        }

        static double zone_extent(List<double[]> poly)
        {
            double m = 0;
            foreach (var a in poly) foreach (var b in poly)
                    m = Math.Max(m, Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2])));
            return m;
        }

        public void calibrate_navig_tool(string tool_cal_path, int tool_ind)
        {
            //var tool_cal_path_orig = textBox_tool_calibr.Text;
            //var tool_cal_path = "tool1_2906_1a";
            var frms_stereo = FrameLoader.loadImages_stereoCV3(@"cam1\" + tool_cal_path, @"cam2\" + tool_cal_path, @"cam3\" + tool_cal_path, FrameType.Test, false);
            Console.WriteLine("load ims_done");
            var ps_calib = new List<Point3d_GL[][]>();
            var ms_calib = new List<Matrix<double>>();
            for (int i = 0; i < frms_stereo.Length; i++)
            {
                var p2d_1 = navigation_processing_get_points2d_3cam(ref frms_stereo[i].im, 0);
                var p2d_2 = navigation_processing_get_points2d_3cam(ref frms_stereo[i].im_sec, 1);
                var p2d_3 = navigation_processing_get_points2d_3cam(ref frms_stereo[i].im_third, 2);
                var ps3d = navigation_processing_get_points3d_3cam(p2d_1, p2d_2, p2d_3, frms_stereo[i].im, frms_stereo[i].im_sec, frms_stereo[i].im_third);

                ps_calib.Add(ps3d);
                tools[tool_ind].get_frame(ps3d);
                ms_calib.Add(tools[tool_ind].matrix_frame);
            }

            var cur_rob = RobotFrame.RobotType.RC5;
            // var qs = test_rob_pos1;
            // var posrob = new RobotFrame(RobotFrame.comp_forv_kinem(qs, 6, false, cur_rob), 0, 0, 0, RobotFrame.RobotType.RC5);



            // RobotFrame.comp_inv_kinem_priv_rc5_real()
            //set_conf_robot_pulse(qs, navig_system.robot.robotType, false, prop_M_base_in_world);
            //--------------------------------------------------------------
            var tcp_cal = tools[tool_ind].calibrate_tool_tcp_4p(ps_calib.ToArray());

        }
    }
}
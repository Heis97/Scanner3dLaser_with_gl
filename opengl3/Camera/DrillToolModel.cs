using Emgu.CV;
using Newtonsoft.Json.Linq;
using OpenGL;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace opengl3
{
    /// <summary>
    /// Модель сверлильного инструмента из STEP, разбитая на три части (STL в системе сборки CAD, мм):
    ///   static - неподвижная (корпус, рельсы, двигатель подачи, маркер): привязана к фланцу через M_cad_in_flange;
    ///   moving - каретка со шпинделем: та же привязка + сдвиг вдоль оси подачи на показание подачи;
    ///   bit    - сверло: по инструменту из лазерной калибровки (M_tool_in_flange, кончик - TCP) + сдвиг подачи.
    /// M_cad_in_flange находится по маркеру: сферы маркера в CAD сопоставляются с точками маркера фланца
    /// из tools_navig.json, затем hand-eye (фланец в системе маркера). Можно сохранить в drill_tool.json.
    /// Положение подачи: PosMm блока сверления (+ - вглубь, вдоль оси инструмента).
    /// </summary>
    public class DrillToolModel
    {
        public string Dir = @"models\drill_tool";
        public bool Loaded { get; private set; }
        public bool Visible = true;
        /// <summary>система кончика сверла в CAD: начало - кончик, Z - к кончику (вглубь)</summary>
        public Matrix<double> M_tip_in_cad;
        /// <summary>направление подачи в CAD (единичный вектор, + - вглубь)</summary>
        public double[] feed_dir_cad = { 0, 0, -1 };
        public double[][] spheres_cad;
        public double sphere_radius = 8;
        /// <summary>показание подачи, при котором каретка стоит как в CAD</summary>
        public double feed_pos_in_cad_mm = 0;
        /// <summary>показание подачи во время лазерной калибровки TCP (обычно 0 - подача в нуле)</summary>
        public double feed_pos_at_laser_mm = 0;
        /// <summary>система CAD во фланце; null - не привязан</summary>
        public Matrix<double> M_cad_in_flange;
        /// <summary>фланец робота в системе CAD (центр посадочной поверхности, Z - от робота к инструменту); null - нет в json</summary>
        public Matrix<double> M_flange_in_cad;
        public string attach_info = "не привязан";

        string stl_static = "static.stl", stl_moving = "moving.stl", stl_bit = "bit.stl";
        float[] v_static, v_moving;          // вершины (для габарита инструмента в оценке расстановки)
        string n_static, n_moving, n_bit;
        bool gl_done;

        string JsonPath => Path.Combine(Dir, "drill_tool.json");

        static Matrix<double> Eye()
        {
            var M = new Matrix<double>(4, 4);
            for (int i = 0; i < 4; i++) M[i, i] = 1;
            return M;
        }
        static double[] Arr(JToken t)
        {
            if (t == null || t.Type != JTokenType.Array) return null;
            var a = (JArray)t;
            var r = new double[a.Count];
            for (int i = 0; i < a.Count; i++) r[i] = (double)a[i];
            return r;
        }

        /// <summary>прочитать drill_tool.json и вершины STL (без OpenGL)</summary>
        public bool Load(out string err)
        {
            err = null;
            Loaded = false;
            try
            {
                if (!File.Exists(JsonPath)) { err = "нет " + JsonPath; return false; }
                var j = JObject.Parse(File.ReadAllText(JsonPath));
                stl_static = (string)j["static"] ?? stl_static;
                stl_moving = (string)j["moving"] ?? stl_moving;
                stl_bit = (string)j["bit"] ?? stl_bit;
                var tip = Arr(j["tip_cad"]); var tz = Arr(j["tip_axis_cad"]); var tx = Arr(j["tip_x_cad"]);
                if (tip == null || tz == null || tx == null) { err = "в drill_tool.json нет tip_cad / tip_axis_cad / tip_x_cad"; return false; }
                var ty = new[] { tz[1] * tx[2] - tz[2] * tx[1], tz[2] * tx[0] - tz[0] * tx[2], tz[0] * tx[1] - tz[1] * tx[0] };
                M_tip_in_cad = Eye();
                for (int r = 0; r < 3; r++) { M_tip_in_cad[r, 0] = tx[r]; M_tip_in_cad[r, 1] = ty[r]; M_tip_in_cad[r, 2] = tz[r]; M_tip_in_cad[r, 3] = tip[r]; }
                feed_dir_cad = Arr(j["feed_dir_cad"]) ?? feed_dir_cad;
                var sp = j["spheres_cad"] as JArray;
                if (sp != null) { spheres_cad = new double[sp.Count][]; for (int i = 0; i < sp.Count; i++) spheres_cad[i] = Arr(sp[i]); }
                if (j["sphere_radius"] != null) sphere_radius = (double)j["sphere_radius"];
                if (j["feed_pos_in_cad_mm"] != null) feed_pos_in_cad_mm = (double)j["feed_pos_in_cad_mm"];
                if (j["feed_pos_at_laser_mm"] != null) feed_pos_at_laser_mm = (double)j["feed_pos_at_laser_mm"];
                var fc = Arr(j["flange_in_cad"]);
                if (fc != null && fc.Length == 16)
                {
                    M_flange_in_cad = new Matrix<double>(4, 4);
                    for (int i = 0; i < 16; i++) M_flange_in_cad[i / 4, i % 4] = fc[i];
                }
                var cf = Arr(j["cad_in_flange"]);
                if (cf != null && cf.Length == 16)
                {
                    M_cad_in_flange = new Matrix<double>(4, 4);
                    for (int i = 0; i < 16; i++) M_cad_in_flange[i / 4, i % 4] = cf[i];
                    attach_info = "привязка из drill_tool.json";
                }
                if (M_cad_in_flange == null && M_flange_in_cad != null)
                {
                    // без привязки по маркеру - по посадке на фланец из CAD (поворот вокруг оси фланца - по оси сверла из лазерной калибровки)
                    M_cad_in_flange = UtilOpenCV.inv(M_flange_in_cad);
                    attach_info = "по фланцу из CAD (flange_in_cad)";
                }
                v_static = ReadStlVertices(Path.Combine(Dir, stl_static));
                v_moving = ReadStlVertices(Path.Combine(Dir, stl_moving));
                Loaded = true;
                return true;
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }

        /// <summary>сохранить параметры подачи и привязку в drill_tool.json (остальное в файле не трогается)</summary>
        public bool Save(out string err)
        {
            err = null;
            try
            {
                var j = JObject.Parse(File.ReadAllText(JsonPath));
                j["feed_pos_in_cad_mm"] = feed_pos_in_cad_mm;
                j["feed_pos_at_laser_mm"] = feed_pos_at_laser_mm;
                if (M_cad_in_flange != null)
                {
                    var a = new JArray();
                    for (int i = 0; i < 16; i++) a.Add(Math.Round(M_cad_in_flange[i / 4, i % 4], 6));
                    j["cad_in_flange"] = a;
                }
                File.WriteAllText(JsonPath, j.ToString());
                return true;
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }

        static float[] ReadStlVertices(string fn)
        {
            var b = File.ReadAllBytes(fn);
            int n = BitConverter.ToInt32(b, 80);
            if (84 + (long)n * 50 > b.Length) throw new Exception(fn + ": не двоичный STL");
            var v = new float[n * 9];
            for (int i = 0; i < n; i++)
                for (int k = 0; k < 9; k++) v[i * 9 + k] = BitConverter.ToSingle(b, 84 + i * 50 + 12 + k * 4);
            return v;
        }

        /// <summary>
        /// привязка по маркеру: сферы маркера в CAD -> точки маркера (tools_navig.json) -> hand-eye (фланец в системе маркера)
        /// </summary>
        public bool AttachByMarker(Matrix<double> M_flange_in_marker, double[][] marker_pts, out string report)
        {
            bool ok = AttachByMarkerImpl(M_flange_in_marker, marker_pts, out report);
            if (!ok && M_cad_in_flange == null) attach_info = "не привязан: " + report;
            return ok;
        }

        /// <summary>
        /// предполагаемая матрица «фланец в системе маркера» для генерации поз hand-eye - из CAD, без калибровки:
        /// сферы маркера в CAD совмещаются с точками маркера фланца из tools_navig.json, фланец - flange_in_cad
        /// </summary>
        public Matrix<double> FlangeInMarkerFromCad(double[][] marker_pts, out string report)
        {
            if (M_flange_in_cad == null) { report = "в drill_tool.json нет flange_in_cad"; return null; }
            var cad_in_marker = CadInMarker(marker_pts, out report, out double rms);
            if (cad_in_marker == null) return null;
            report = "по CAD: СКО совмещения сфер CAD и маркера " + Math.Round(rms, 2) + " мм";
            return cad_in_marker * M_flange_in_cad;
        }

        /// <summary>система CAD в системе маркера (совмещение сфер CAD с точками маркера); null - не совпали</summary>
        Matrix<double> CadInMarker(double[][] marker_pts, out string report, out double rms)
        {
            report = null; rms = -1;
            if (spheres_cad == null || spheres_cad.Length < 3) { report = "в drill_tool.json нет сфер маркера"; return null; }
            if (marker_pts == null || marker_pts.Length < 3) { report = "нет точек маркера на фланце (нет tools_navig.json рядом с программой или в нём нет инструмента маркера фланца)"; return null; }
            var sph = new List<CtMarkerFinder.Sphere>();
            foreach (var c in spheres_cad) sph.Add(new CtMarkerFinder.Sphere { center = new Point3d_GL(c[0], c[1], c[2]), radius = sphere_radius });
            double tol = CtMarkerFinder.MatchTolMm;
            CtMarkerFinder.MatchTolMm = Math.Max(tol, 3.0);
            CtMarkerFinder.Result res;
            try { res = CtMarkerFinder.MatchSpheres(sph, marker_pts); }
            finally { CtMarkerFinder.MatchTolMm = tol; }
            if (res.error != null || res.marker_in_model == null)
            {
                report = "сферы CAD (" + spheres_cad.Length + " шт) не совпали с точками маркера фланца из tools_navig.json (" + marker_pts.Length + " шт): " + res.error +
                    ". Маркер на фланце - не тот, что в CAD?";
                return null;
            }
            rms = res.rms_mm;
            return UtilOpenCV.inv(res.marker_in_model);
        }

        bool AttachByMarkerImpl(Matrix<double> M_flange_in_marker, double[][] marker_pts, out string report)
        {
            report = null;
            if (spheres_cad == null || spheres_cad.Length < 3) { report = "в drill_tool.json нет сфер маркера"; return false; }
            if (M_flange_in_marker == null) { report = "нет hand-eye маркера на фланце"; return false; }
            if (marker_pts == null || marker_pts.Length < 3) { report = "нет точек маркера на фланце (нет tools_navig.json рядом с программой или в нём нет инструмента маркера фланца)"; return false; }
            var sph = new List<CtMarkerFinder.Sphere>();
            foreach (var c in spheres_cad) sph.Add(new CtMarkerFinder.Sphere { center = new Point3d_GL(c[0], c[1], c[2]), radius = sphere_radius });
            // сферы CAD и точки калибровки маркера отличаются на изготовление: допуск шире, чем при поиске на КТ
            double tol = CtMarkerFinder.MatchTolMm;
            CtMarkerFinder.MatchTolMm = Math.Max(tol, 3.0);
            CtMarkerFinder.Result res;
            try { res = CtMarkerFinder.MatchSpheres(sph, marker_pts); }
            finally { CtMarkerFinder.MatchTolMm = tol; }
            if (res.error != null || res.marker_in_model == null)
            {
                report = "сферы CAD (" + spheres_cad.Length + " шт) не совпали с точками маркера фланца из tools_navig.json (" + marker_pts.Length + " шт): " + res.error +
                    ". Если маркер на фланце другой, задайте cad_in_flange в drill_tool.json вручную";
                return false;
            }
            // res.marker_in_model: точки маркера -> CAD
            var cad_in_marker = UtilOpenCV.inv(res.marker_in_model);
            M_cad_in_flange = UtilOpenCV.inv(M_flange_in_marker) * cad_in_marker;
            attach_info = "по маркеру: СКО совмещения сфер CAD и tools_navig.json " + Math.Round(res.rms_mm, 2) + " мм";
            report = attach_info;
            return true;
        }

        /// <summary>
        /// сравнение кончика сверла по CAD (через привязку и подачу при калибровке) с TCP лазерной калибровки:
        /// расхождение показывает ошибки hand-eye, сборки и вылета сверла
        /// </summary>
        public string CompareWithLaser(Matrix<double> M_tool_in_flange)
        {
            if (M_cad_in_flange == null || M_tool_in_flange == null || M_tip_in_cad == null) return "нет привязки или инструмента";
            var tip_cad_flange = M_cad_in_flange * FeedShift(feed_pos_at_laser_mm - feed_pos_in_cad_mm) * M_tip_in_cad;
            double dx = tip_cad_flange[0, 3] - M_tool_in_flange[0, 3], dy = tip_cad_flange[1, 3] - M_tool_in_flange[1, 3], dz = tip_cad_flange[2, 3] - M_tool_in_flange[2, 3];
            // разложение вдоль оси сверла и поперёк
            double ax = dx * M_tool_in_flange[0, 2] + dy * M_tool_in_flange[1, 2] + dz * M_tool_in_flange[2, 2];
            double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            double lat = Math.Sqrt(Math.Max(0, d * d - ax * ax));
            double c = tip_cad_flange[0, 2] * M_tool_in_flange[0, 2] + tip_cad_flange[1, 2] * M_tool_in_flange[1, 2] + tip_cad_flange[2, 2] * M_tool_in_flange[2, 2];
            double ang = Math.Acos(Math.Max(-1, Math.Min(1, c))) * 180 / Math.PI;
            var ci = CultureInfo.InvariantCulture;
            return "кончик по CAD - кончик по лазеру: " + d.ToString("0.0", ci) + " мм (поперёк оси " + lat.ToString("0.0", ci) +
                ", вдоль " + ax.ToString("0.0", ci) + "), угол осей " + ang.ToString("0.0", ci) + " град";
        }

        Matrix<double> FeedShift(double mm)
        {
            var T = Eye();
            T[0, 3] = feed_dir_cad[0] * mm; T[1, 3] = feed_dir_cad[1] * mm; T[2, 3] = feed_dir_cad[2] * mm;
            return T;
        }

        /// <summary>габарит корпуса (static + moving, без сверла) в системе кончика инструмента - блок для оценки расстановки</summary>
        public bool BoxInTool(Matrix<double> M_tool_in_flange, double feed_mm, out Point3d_GL center, out Point3d_GL size)
        {
            center = new Point3d_GL(); size = new Point3d_GL();
            if (M_cad_in_flange == null || M_tool_in_flange == null || v_static == null || v_moving == null) return false;
            var inv = UtilOpenCV.inv(M_tool_in_flange);
            var Ms = inv * M_cad_in_flange;
            var Mm = Ms * FeedShift(feed_mm - feed_pos_in_cad_mm);
            double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue }, mx = { double.MinValue, double.MinValue, double.MinValue };
            void acc(float[] v, Matrix<double> M)
            {
                double[] m = new double[12];
                for (int r = 0; r < 3; r++) for (int c = 0; c < 4; c++) m[r * 4 + c] = M[r, c];
                for (int i = 0; i < v.Length; i += 3)
                    for (int r = 0; r < 3; r++)
                    {
                        double p = m[r * 4] * v[i] + m[r * 4 + 1] * v[i + 1] + m[r * 4 + 2] * v[i + 2] + m[r * 4 + 3];
                        if (p < mn[r]) mn[r] = p;
                        if (p > mx[r]) mx[r] = p;
                    }
            }
            acc(v_static, Ms);
            acc(v_moving, Mm);
            center = new Point3d_GL((mn[0] + mx[0]) / 2, (mn[1] + mx[1]) / 2, (mn[2] + mx[2]) / 2);
            size = new Point3d_GL(mx[0] - mn[0], mx[1] - mn[1], mx[2] - mn[2]);
            return true;
        }

        void InitGl(GraphicGL g)
        {
            gl_done = true;
            try
            {
                n_static = g.add_buff_gl(new Model3d(Path.Combine(Dir, stl_static), false, 1), new Color3d_GL(0.62f, 0.62f, 0.64f), PrimitiveType.Triangles, "drill_tool_static");
                n_moving = g.add_buff_gl(new Model3d(Path.Combine(Dir, stl_moving), false, 1), new Color3d_GL(1.0f, 0.55f, 0.15f), PrimitiveType.Triangles, "drill_tool_moving");
                n_bit = g.add_buff_gl(new Model3d(Path.Combine(Dir, stl_bit), false, 1), new Color3d_GL(0.9f, 0.1f, 0.1f), PrimitiveType.Triangles, "drill_tool_bit");
            }
            catch (Exception ex) { Console.WriteLine("DrillToolModel: " + ex.Message); }
        }

        /// <summary>
        /// каждый кадр: base_m - база робота в сцене, M_flange - фланец в базе, M_tool - инструмент лазерной калибровки,
        /// feed_mm - показание подачи
        /// </summary>
        public void Draw(GraphicGL g, Matrix<double> base_m, Matrix<double> M_flange, Matrix<double> M_tool, double feed_mm, bool scene_visible)
        {
            if (!Loaded || g == null) return;
            if (!gl_done) InitGl(g);
            bool show = scene_visible && Visible && M_flange != null;
            bool attached = M_cad_in_flange != null;
            if (n_static != null) g.buffersGl.setVisibleobj(n_static, show && attached);
            if (n_moving != null) g.buffersGl.setVisibleobj(n_moving, show && attached);
            if (n_bit != null) g.buffersGl.setVisibleobj(n_bit, show && (M_tool != null || attached));
            if (!show) return;
            var F = base_m * M_flange;
            if (attached)
            {
                var Ms = F * M_cad_in_flange;
                if (n_static != null) g.buffersGl.setMatrobj(n_static, 0, UtilMatr.to_matrix(Ms));
                if (n_moving != null) g.buffersGl.setMatrobj(n_moving, 0, UtilMatr.to_matrix(Ms * FeedShift(feed_mm - feed_pos_in_cad_mm)));
            }
            if (n_bit != null)
            {
                Matrix<double> Mb;
                if (M_tool != null)
                {
                    // сверло: кончик - TCP лазерной калибровки, сдвинутый подачей вдоль оси инструмента
                    var Tz = Eye(); Tz[2, 3] = feed_mm - feed_pos_at_laser_mm;
                    Mb = F * M_tool * Tz * UtilOpenCV.inv(M_tip_in_cad);
                }
                else Mb = F * M_cad_in_flange * FeedShift(feed_mm - feed_pos_in_cad_mm);
                g.buffersGl.setMatrobj(n_bit, 0, UtilMatr.to_matrix(Mb));
            }
        }
    }
}

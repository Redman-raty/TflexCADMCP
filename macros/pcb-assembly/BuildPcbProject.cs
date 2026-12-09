using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Color = System.Drawing.Color;
using TFlex;
using TFlex.Model;
using TFlex.Model.Model2D;
using TFlex.Model.Model3D;
using TFlex.Model.Model3D.Geometry;
using Cad = TFlex.Application;

namespace PcbHomework
{
    public partial class BuildPcbProject
    {
        public static void Build()
        {
            using (var dialog = new OpenFileDialog { Filter = "Параметры проекта (*.json)|*.json" })
            {
                var host = Cad.ActiveDocument;
                if (host != null && !string.IsNullOrEmpty(host.FileName))
                    dialog.InitialDirectory = Path.GetDirectoryName(host.FileName);
                if (dialog.ShowDialog() != DialogResult.OK) return;
                string path = dialog.FileName;
                try
                {
                    var input = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }
                        .Deserialize<ProjectInput>(File.ReadAllText(path, Encoding.UTF8));
                    Validate(input);
                    var root = NewOutput(Path.GetDirectoryName(path), "PCB");
                    Run(input, root, delegate { });
                    MessageBox.Show(root, "Созданы модели и заготовки чертежей");
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Ошибка построения"); }
            }
        }

        public static void CheckCopy()
        {
            using (var dialog = new OpenFileDialog
                { Title = "Выберите Описание_работы.txt из распакованной копии", Filter = "Описание работы (*.txt)|*.txt" })
            {
                if (dialog.ShowDialog() != DialogResult.OK) return;
                try
                {
                    int count = CheckDirectory(Path.GetDirectoryName(dialog.FileName));
                    MessageBox.Show("Открыто файлов GRS: " + count + ". Внешние ссылки проверены.", "Проверка копии");
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Ошибка проверки копии"); }
            }
        }

        internal static int CheckDirectory(string root, Action<string> stage = null)
        {
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var existing = new HashSet<Document>();
            foreach (var doc in Cad.Documents) existing.Add(doc);
            int count = 0;
            bool course = Directory.Exists(Path.Combine(root, "Детали"));
            string[] folders = course ? new[] { "Детали", "Чертежи", "." } : new[] { "3D-сборка", "Документация" };
            foreach (string folder in folders)
            {
                string[] paths = Directory.GetFiles(Path.Combine(root, folder), "*.grs",
                    course ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories);
                Require(paths.Length > 0, "Нет GRS в " + folder);
                foreach (string path in paths)
                {
                    if (stage != null)
                        stage("reopen_and_check_links/" + folder + "/" + Path.GetFileName(path));
                    var doc = Cad.OpenDocument(path, new OpenDocumentOptions
                        { ReadOnly = true, Visible = false, ForceNewObject = true, ThrowOnError = true,
                            FileLinksRefreshMode = Cad.FileLinksRefreshMode.AutoRefresh });
                    if (doc == null || existing.Contains(doc))
                        throw new IOException("Не удалось отдельно открыть " + path);
                    try
                    {
                        foreach (FileLink link in doc.FileLinks)
                        {
                            if (link.IsEmbedded || link.IsEmpty) continue;
                            if (string.Equals(link.FilePath, @"Background\Grey-blue T-FLEX 16.jpg", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(link.FilePath, @"Environment\Beige_3_light.hdr", StringComparison.OrdinalIgnoreCase))
                                continue; // Stock viewport background and lighting.
                            string resolved = link.FullFilePath;
                            if (string.IsNullOrEmpty(resolved) ||
                                !Path.GetFullPath(resolved).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                                !File.Exists(resolved))
                                throw new IOException(Path.GetFileName(path) + ": ссылка за пределами копии или отсутствует — " + link.FilePath);
                        }
                        foreach (var fragment in Document3D.GetOperations(doc).OfType<Fragment3D>())
                            BoundsZ(fragment);
                        foreach (var projection in doc.GetObjects().OfType<Projection>())
                            if (new ProjectionOutlineArray(projection).Length == 0)
                                throw new IOException("Пустая проекция: " + path);
                        count++;
                    }
                    finally { doc.Close(); }
                }
            }
            return count;
        }

        internal static string NewOutput(string folder, string prefix)
        {
            return Path.Combine(folder, prefix + "-" +
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N"));
        }

        internal static string ModelsFolder(string root, ProjectInput input)
        {
            return Path.Combine(root, input.course == null || input.history != null ? "3D-сборка" : "Детали");
        }

        internal static string DrawingsFolder(string root, ProjectInput input)
        {
            return Path.Combine(root, input.course == null || input.history != null ? "Документация" : "Чертежи");
        }

        internal static string AssemblyPath(string root, ProjectInput input, AssemblyInput assembly)
        {
            return input.course == null || input.history != null ? Grs(ModelsFolder(root, input), assembly.id) :
                assembly.pcb_only ? Grs(ModelsFolder(root, input), assembly.id) : Grs(root, "Сборка платы и корпуса");
        }

        internal static object[] Run(ProjectInput input, string root, Action<string> stage)
        {
            string models = Directory.CreateDirectory(ModelsFolder(root, input)).FullName;
            string drawings = Directory.CreateDirectory(DrawingsFolder(root, input)).FullName;
            Directory.CreateDirectory(Path.Combine(root, "Визуализация"));
            string log = Path.Combine(root, "Построение.log");
            var report = new List<string> { "ФИО, группа: " + input.student, "Вариант: " + input.variant,
                "САПР: T-FLEX CAD " + typeof(Document).Assembly.GetName().Version, "" };
            var extents = new Dictionary<string, double[]>();
            var measurements = new List<object>();
            try
            {
                foreach (PartInput part in input.parts)
                {
                    stage("part/" + part.id);
                    if (part.kind == "pcb")
                        report.Add("PCB — " + part.name + " (" + part.revision + "), толщина заготовки " +
                            (part.features[0].z[1] - part.features[0].z[0]).ToString("G", CultureInfo.InvariantCulture) + " мм");
                    report.Add(part.id + " — " + part.source);
                    string model = Grs(models, part.id);
                    extents.Add(part.id, CreatePart(part, model, stage, input.history));
                    stage("drawing/" + part.id);
                    CreateDrawing(Grs(drawings, part.id), model, part.name, part.scale, part.marking, input.course, part, null, input.history);
                    File.AppendAllText(log, "Деталь и лист: " + part.id + Environment.NewLine);
                }
                foreach (AssemblyInput assembly in input.assemblies)
                {
                    stage("assembly/" + assembly.id);
                    string model = AssemblyPath(root, input, assembly);
                    var checks = CreateAssembly(assembly, model, models, extents, stage, measurements, input.history);
                    stage("drawing/" + assembly.id);
                    string drawing = input.course != null && !assembly.pcb_only ? "00-Сборка платы и корпуса" : assembly.id;
                    CreateDrawing(Grs(drawings, drawing), model, assembly.name + " СБ", assembly.scale, null, input.course, null, assembly, input.history);
                    report.Add("Сборка: " + RelativeLink(Path.Combine(root, "Описание_работы.txt"), model) + " — " + assembly.name);
                    report.AddRange(checks);
                    File.AppendAllText(log, "Сборка и лист: " + assembly.id + Environment.NewLine);
                }
                report.AddRange(new[] { "", "Монтаж и снятие: [указать порядок и крепление]",
                    "Доступ: [проверить разъёмы, ответные части и органы управления]",
                    "Пересечения и зазоры: [сверить результаты расчёта по модели]",
                    "Спорные позиции, упрощения и принятые размеры: [заполнить]",
                    "Для балла за 3D-печать: [материал, технология, ориентация, толщины, зазоры, поддержки]" });
                stage("report");
                File.WriteAllLines(Path.Combine(root, "Описание_работы.txt"), report, new UTF8Encoding(true));
                return measurements.ToArray();
            }
            catch (Exception ex)
            {
                File.AppendAllText(log, ex + Environment.NewLine);
                throw new InvalidOperationException("Построение прервано. Протокол: " + log, ex);
            }
        }

        internal static double[] CreatePart(PartInput part, string path, Action<string> stage, HistoryPrototypes history = null)
        {
            Operation body = null;
            var groups = new Dictionary<string, Operation>(StringComparer.Ordinal);
            bool separate = part.features.Any(f => !string.IsNullOrEmpty(f.body));
            double[] extent = null;
            CreateDocument(path, true, doc =>
            {
                for (int i = 0; i < part.features.Length; i++)
                {
                    FeatureInput feature = part.features[i];
                    string name = (i + 1) + ". " + feature.name;
                    stage("part/" + part.id + "/" + name);
                    // A distinct XY sketch keeps overlapping tool contours independent.
                    var plane = Plane(doc, "Эскиз " + name);
                    var area = new Area(doc) { Page = plane.Page };
                    var contour = area.AppendContour();
                    if (feature.circle != null)
                    {
                        double[] c = feature.circle;
                        var circle = new CircleOutline(doc, Point(doc, plane.Page, c[0], c[1]), c[2])
                            { Page = plane.Page };
                        circle.Regenerate(true);
                        new OutlineContourSegment(contour) { Outline = circle };
                    }
                    else
                    {
                        Node start = Point(doc, plane.Page, feature.start[0], feature.start[1]);
                        Node from = start;
                        for (int edgeIndex = 0; edgeIndex < feature.edges.Length; edgeIndex++)
                        {
                            double[] edge = feature.edges[edgeIndex];
                            Node to = edgeIndex == feature.edges.Length - 1 ? start : Point(doc, plane.Page, edge[0], edge[1]);
                            Outline outline = edge.Length == 2 ? (Outline)new SegmentOutline(doc, from, to) :
                                new ThreePointArcOutline(doc, from, Point(doc, plane.Page, edge[2], edge[3]), to);
                            outline.Page = plane.Page;
                            outline.Regenerate(true);
                            new OutlineContourSegment(contour) { Outline = outline };
                            from = to;
                        }
                    }
                    var profile = new AreaProfile(doc) { Area = area, WorkSurface = plane };
                    var solid = ExtrudeFeature(doc, profile, "Выталкивание " + name, feature);
                    if (separate)
                    {
                        Operation previous;
                        if (!groups.TryGetValue(feature.body, out previous))
                            groups.Add(feature.body, solid);
                        else
                            groups[feature.body] = Combine(doc, previous, solid, feature.op == "cut", name);
                    }
                    else
                        body = body == null ? (Operation)solid : Combine(doc, body, solid, feature.op == "cut", name);
                }
                if (separate)
                {
                    foreach (var group in groups)
                        group.Value.Name = group.Key;
                }
                else
                    body.Name = part.name;
                if (!separate && !string.IsNullOrEmpty(part.color))
                {
                    var parameters = new MaterialParameters { Name = part.material ?? part.name,
                        DiffuseColor2 = ColorTranslator(part.color), AmbientColor2 = ColorTranslator(part.color) };
                    body.Material = new MaterialParameter(new Material(doc, parameters));
                }
                if (part.marking != null)
                {
                    stage("part/" + part.id + "/marking");
                    var m = part.marking;
                    var plane = Plane(doc, "Маркировка");
                    var text = new LineText(doc)
                        { Page = plane.Page, X = -m.at[0], Y = -m.at[1], Angle = 180, TextValue = m.value };
                    var font = text.FontStyle;
                    font.FontName = "Arial";
                    font.Size = m.size;
                    var profile = new TextProfile(doc) { WorkSurface = plane, Text = text };
                    var mark = Extrude(doc, profile, m.value, m.at[2] - 0.002, m.at[2] + m.relief);
                    if (separate)
                        groups.Add("Маркировка", mark);
                    else
                        body = Combine(doc, body, mark, false, part.name + " — " + m.value);
                }
                if (part.artwork != null && part.artwork.Length > 0)
                {
                    var plane = Plane(doc, "Маркировка исходной EasyEDA");
                    foreach (var mark in part.artwork)
                    {
                        var label = new LineText(doc) { Page = plane.Page, X = -mark.at[0], Y = -mark.at[1],
                            Angle = 180 + mark.angle, TextValue = mark.value };
                        label.FontStyle.FontName = "Arial";
                        label.FontStyle.Bold = true;
                        label.FontStyle.Size = mark.size;
                        var profile = new TextProfile(doc) { WorkSurface = plane, Text = label };
                        var legend = Extrude(doc, profile, "Шелкография " + mark.value, mark.at[2], mark.at[2] + mark.relief);
                        if (separate) groups.Add(legend.Name, legend);
                    }
                }
            }, doc =>
            {
                if (separate || history != null && !string.IsNullOrEmpty(part.color))
                    ApplyBodyAppearance(doc, part, path);
                if (separate)
                {
                    var bounds = groups.Values.Select(BoundsZ).ToArray();
                    extent = new[] { bounds.Min(b => b[0]), bounds.Max(b => b[1]) };
                }
                else extent = BoundsZ(body);
                if (part.marking != null &&
                    Math.Abs(extent[1] - (part.marking.at[2] + part.marking.relief)) > 0.001)
                    throw new InvalidOperationException("Высота маркировки: " + part.id);
            }, () => stage("part/" + part.id + "/rebuild"), history == null ? null : history.model);
            return extent;
        }

        private static StandardWorkplane Plane(Document doc, string name)
        {
            var page = new Page(doc, PageType.Workplane) { Name = name };
            return new StandardWorkplane(doc, StandardWorkplane.StandardType.Top, page) { Name = name };
        }

        private static Node Point(Document doc, Page page, double x, double y)
        {
            // The T-FLEX Top workplane reverses both page axes relative to world XY.
            return new FreeNode(doc, -x, -y) { Page = page };
        }

        private static BoundedExtrusion Extrude(Document doc, Profile profile, string name, double low, double high)
        {
            var solid = new BoundedExtrusion(doc) { Name = name };
            solid.Profile.Add(profile.Geometry.SheetContour);
            solid.Bound1.Offset = 0;
            solid.Bound2.Offset = high - low;
            if (low != 0)
            {
                solid.Transformations.SourceCSType = TransformationLCSType.Global;
                solid.Transformations.AddBaseTransfGroup().AddMoveTransf(TFlex.Model.Model3D.TransformationCoordinate.Z, low);
            }
            return solid;
        }

        private static BoundedExtrusion ExtrudeFeature(Document doc, Profile profile, string name, FeatureInput feature)
        {
            double low = feature.z[0], high = feature.z[1];
            if (feature.axis != "X" && feature.axis != "Y")
                return Extrude(doc, profile, name, low, high);
            bool alongX = feature.axis == "X";
            var origin = alongX ? new Point3D(low / 1000, 0, 0) : new Point3D(0, high / 1000, 0);
            var normal = alongX ? new Direction(1, 0, 0) : new Direction(0, -1, 0);
            var u = alongX ? new Direction(0, 1, 0) : new Direction(1, 0, 0);
            var v = new Point3D(alongX ? 0 : 1, alongX ? 1 : 0, 0);
            var extrusion = Extrude(doc, profile, name, 0, high - low);
            extrusion.Transformations.SourceCSType = TransformationLCSType.Global;
            using (var map = AffineTransformation.MoveToLCS(origin, normal, u))
            {
                var test = new Point3D(1, 0, 0) * map;
                bool forward = Math.Abs(test.X - origin.X - v.X) < 1e-8 &&
                    Math.Abs(test.Y - origin.Y - v.Y) < 1e-8 && Math.Abs(test.Z) < 1e-8;
                using (var placement = forward ? new AffineTransformation(map) : map.Inverse())
                    extrusion.Transformations.AddBaseTransfGroup().AddMap(placement);
            }
            return extrusion;
        }

        private static Operation Combine(Document doc, Operation body, Operation tool, bool cut, string name)
        {
            var result = new BooleanOperation(doc) { Name = name, Function = cut ?
                BooleanOperation.FunctionType.Subtract : BooleanOperation.FunctionType.Unite };
            result.FirstOperands.Add(new BooleanOperation.OperandsArray.Operand(body, false));
            result.SecondOperands.Add(new BooleanOperation.OperandsArray.Operand(tool, false));
            return result;
        }

        private static List<string> CreateAssembly(AssemblyInput input, string path, string models,
            Dictionary<string, double[]> extents, Action<string> stage, List<object> measurements, HistoryPrototypes history)
        {
            var fragments = new List<Fragment3D>();
            var report = new List<string>();
            CreateDocument(path, true, doc =>
            {
                for (int i = 0; i < input.instances.Length; i++)
                {
                    var item = input.instances[i];
                    stage("assembly/" + input.id + "/" + item.name);
                    string source = Grs(models, item.part);
                    var fragment = new Fragment3D(source, doc, false, false) { Name = item.name };
                    SetRelativeLink(fragment.FileLink, source, RelativeLink(path, source));
                    var transformations = fragment.Transformations;
                    transformations.SourceCSType = TransformationLCSType.Global;
                    var placement = transformations.AddBaseTransfGroup();
                    placement.Name = "Размещение компонента";
                    using (var matrix = PlacementMatrix(item)) placement.AddMap(matrix);
                    fragments.Add(fragment);
                }
            }, doc =>
            {
                for (int i = 0; i < fragments.Count; i++)
                {
                    var item = input.instances[i];
                    stage("assembly/" + input.id + "/placement/" + item.name);
                    var local = extents[item.part];
                    var global = BoundsZ(fragments[i]);
                    double low = item.at[2] + (item.bottom ? -local[1] : local[0]);
                    double high = item.at[2] + (item.bottom ? -local[0] : local[1]);
                    CheckZ(global, low, high, input.id + "/" + item.name);
                }
                stage("assembly/" + input.id + "/measure");
                measurements.Add(MeasureAssembly(input, fragments, fragments.Select(SolidBodies).ToArray(), report));
            }, () => stage("assembly/" + input.id + "/rebuild"), history == null ? null : history.model);
            return report;
        }

        private static void CheckZ(double[] actual, double low, double high, string name)
        {
            if (Math.Abs(actual[0] - low) > 0.001 || Math.Abs(actual[1] - high) > 0.001)
                throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                    "Неверный диапазон Z: {0}; получено [{1:G6}, {2:G6}], ожидалось [{3:G6}, {4:G6}] мм.",
                    name, actual[0], actual[1], low, high));
        }

        private static AffineTransformation PlacementMatrix(PlacementInput item)
        {
            double angle = item.angle * Math.PI / 180;
            var origin = new Point3D(item.at[0] / 1000, item.at[1] / 1000, item.at[2] / 1000);
            using (var matrix = AffineTransformation.MoveToLCS(origin,
                new TFlex.Model.Model3D.Geometry.Direction(0, 0, item.bottom ? -1 : 1),
                new TFlex.Model.Model3D.Geometry.Direction(Math.Cos(angle), Math.Sin(angle), 0)))
            {
                var transformed = new Point3D(0, 0, 0) * matrix;
                var axis = new Point3D(1, 0, 0) * matrix;
                bool mapsFrame = Math.Abs(transformed.X - origin.X) < 1e-8 &&
                    Math.Abs(transformed.Y - origin.Y) < 1e-8 && Math.Abs(transformed.Z - origin.Z) < 1e-8 &&
                    Math.Abs(axis.X - transformed.X - Math.Cos(angle)) < 1e-8 &&
                    Math.Abs(axis.Y - transformed.Y - Math.Sin(angle)) < 1e-8;
                return mapsFrame ? new AffineTransformation(matrix) : matrix.Inverse();
            }
        }

        private static object MeasureAssembly(AssemblyInput input, List<Fragment3D> fragments, ModelBody[][] bodies, List<string> report)
        {
            var zRanges = fragments.Select(BoundsZ).ToArray();
            var missing = fragments.Where((f, index) => bodies[index].Length == 0).Select(f => f.Name).ToArray();
            var boxes = bodies.Select(group => group.Select(body => body.FindBoundBox()).ToArray()).ToArray();
            if (missing.Length > 0)
                report.Add("Требуется ручная проверка геометрии: " + string.Join(", ", missing));

            var clashes = new List<string>();
            var collisionBodies = new List<object>();
            for (int i = 0; i < bodies.Length; i++)
            {
                var a = zRanges[i];
                for (int j = i + 1; j < bodies.Length; j++)
                {
                    var b = zRanges[j];
                    if (a[1] <= b[0] || b[1] <= a[0]) continue;
                    if (!boxes[i].Any(lhs => boxes[j].Any(rhs =>
                        !lhs.Valid || !rhs.Valid || lhs.Maximum.X > rhs.Minimum.X && rhs.Maximum.X > lhs.Minimum.X &&
                        lhs.Maximum.Y > rhs.Minimum.Y && rhs.Maximum.Y > lhs.Minimum.Y))) continue;
                    if (Intersects(bodies[i], bodies[j]))
                    {
                        clashes.Add(fragments[i].Name + " / " + fragments[j].Name);
                        if (fragments[i].Name == "A1" && (fragments[j].Name == "RESET" || fragments[j].Name == "FUNC"))
                        {
                            foreach (var first in bodies[i])
                            foreach (var second in bodies[j])
                            {
                                if (first.ClashBody(second) != BaseBody.TypeOfClashing.TrueIntersect) continue;
                                collisionBodies.Add(new { component = fragments[j].Name, pcb = DescribeBody(first),
                                    part = DescribeBody(second), kernel = first.Clash(second, true, true).Select(c => c.Type.ToString()).ToArray() });
                            }
                        }
                    }
                }
            }
            report.Add(clashes.Count == 0 ? "Пересечения: среди проверенных тел не найдены." :
                "Пересечения: " + string.Join(", ", clashes));

            var indices = input.instances.Select((item, index) => new { item.name, index })
                .ToDictionary(item => item.name, item => item.index, StringComparer.OrdinalIgnoreCase);
            var clearances = new List<object>();
            foreach (var pair in input.clearances ?? new string[0][])
            {
                var first = bodies[indices[pair[0]]];
                var second = bodies[indices[pair[1]]];
                string label = "Минимальное расстояние " + pair[0] + " / " + pair[1] + ": ";
                if (first.Length == 0 || second.Length == 0)
                {
                    report.Add(label + "измерить вручную");
                    clearances.Add(new { instances = pair, status = "unavailable", distance_mm = (double?)null });
                    continue;
                }
                if (Intersects(first, second))
                {
                    report.Add(label + "тела пересекаются");
                    clearances.Add(new { instances = pair, status = "intersection", distance_mm = (double?)null });
                    continue;
                }
                var distances = from a in first from b in second
                    let range = a.RangeTopol(b)
                    where range != null && range.Distance >= 0 && !double.IsInfinity(range.Distance)
                    select range.Distance;
                double gap = distances.DefaultIfEmpty(double.PositiveInfinity).Min();
                report.Add(label + (double.IsInfinity(gap) ? "измерить вручную" :
                    (gap * 1000).ToString("0.###", CultureInfo.InvariantCulture) + " мм"));
                clearances.Add(new { instances = pair, status = double.IsInfinity(gap) ? "unavailable" : "measured",
                    distance_mm = double.IsInfinity(gap) ? (double?)null : Math.Round(gap * 1000, 6) });
            }
            return new { assembly = input.id, intersections = clashes, collision_bodies = collisionBodies,
                unchecked_instances = missing, clearances,
                instance_z_mm = fragments.Select((fragment, i) => new { name = fragment.Name, bounds = zRanges[i] }).ToArray() };
        }

        private static object DescribeBody(ModelBody body)
        {
            var box = body.FindBoundBox();
            return new { body.FragmentChainPathName, body.Index,
                minimum = new[] { box.Minimum.X * 1000, box.Minimum.Y * 1000, box.Minimum.Z * 1000 },
                maximum = new[] { box.Maximum.X * 1000, box.Maximum.Y * 1000, box.Maximum.Z * 1000 } };
        }

        private static bool Intersects(ModelBody[] first, ModelBody[] second)
        {
            return first.Any(a => second.Any(b => a.ClashBody(b) == BaseBody.TypeOfClashing.TrueIntersect));
        }

        private static ModelBody[] SolidBodies(Operation operation)
        {
            var solid = operation.Geometry.Solid;
            return solid == null || !solid.Valid ? new ModelBody[0] :
                Enumerable.Range(0, solid.Length).Select(i => solid[i]).Where(b => b != null).ToArray();
        }

        private static double[] BoundsZ(Operation operation)
        {
            // ModelBody uses the same transformed geometry as export and the 3D scene.
            var boxes = SolidBodies(operation).Select(body => body.FindBoundBox()).ToArray();
            if (boxes.Length == 0)
                throw new InvalidOperationException("Нет геометрии: " + operation.Name);
            return new[] { boxes.Min(box => Math.Min(box.Minimum.Z, box.Maximum.Z)) * 1000,
                boxes.Max(box => Math.Max(box.Minimum.Z, box.Maximum.Z)) * 1000 };
        }

        private static void CreateDrawing(string path, string source, string title, double scale, MarkingInput marking,
            CourseInput course, PartInput part, AssemblyInput assembly, HistoryPrototypes history)
        {
            var projections = new List<Projection>();
            CreateDocument(path, false, doc =>
            {
                var page = doc.GetPages().FirstOrDefault(p => p.PageType == PageType.Normal) ??
                    new Page(doc, PageType.Normal);
                page.Name = "Чертёж";
                page.Rectangle = course == null ? new TFlex.Drawing.Rectangle(0, 0, 297, 210) :
                    new TFlex.Drawing.Rectangle(0, 0, 420, 297);
                if (course == null)
                {
                    new LineText(doc) { Page = page, X = 24, Y = 15, TextValue = title };
                    if (marking != null)
                        new LineText(doc) { Page = page, X = 24, Y = 23, TextValue = "Маркировка: " + marking.value };
                }
                else CourseSheet(doc, page, title, scale, course, part, assembly);
                var types = new[] { ProjectionType.FrontProjection, ProjectionType.TopProjection,
                    ProjectionType.BottomProjection, ProjectionType.AxonometricProjection };
                for (int i = 0; i < types.Length; i++)
                {
                    var projection = new SimpleDrawingProjection(doc, page);
                    if (!projection.FromFile(source, ""))
                        throw new IOException("Не удалось создать проекцию из " + source);
                    SetRelativeLink(projection.FileLink, source, RelativeLink(path, source));
                    projection.SetViewType(types[i]);
                    if (history != null)
                    {
                        projection.ProjectionClass = ProjectionClass.HiddenRemoved;
                        projection.RecognizeLines = true;
                        projection.CreateTangentEdges = true;
                        projection.AxisCreate = false;
                        projection.VisibleLineWidth = .40;
                        projection.SmoothLineWidth = .18;
                    }
                    projection.Scale = scale;
                    if (i == 1 && part != null && part.kind == "resistor")
                        projection.Angle = 180;
                    projection.SetTiePoint(course == null ? (i % 2 == 0 ? 85 : 215) : (i % 2 == 0 ? 112 : 313),
                        course == null ? (i < 2 ? 150 : 65) : (i < 2 ? 218 : i == 3 ? 116 : 109));
                    projections.Add(projection);
                }
            }, doc =>
            {
                if (projections.Any(p => new ProjectionOutlineArray(p).Length == 0))
                    throw new InvalidOperationException("Есть пустые проекции: " + title);
            }, prototype: history == null ? null : history.drawing);
            if (course != null) ExportSheetPdf(path);
        }

        private static Color ColorTranslator(string hex)
        {
            return System.Drawing.ColorTranslator.FromHtml(hex);
        }

        private static void CourseSheet(Document doc, Page page, string title, double scale, CourseInput course,
            PartInput part, AssemblyInput assembly)
        {
            double x0 = 230, y0 = 5, x1 = 415, y1 = 60;
            Action<double, double, double, double, double> line = (x, y, u, v, w) =>
                 new SegmentOutline(doc, SheetPoint(doc, page, x, y), SheetPoint(doc, page, u, v))
                    { Page = page, LineWidth = w };
            Action<double, double, double, string> label = (x, y, h, value) =>
            {
                if (string.IsNullOrEmpty(value)) return;
                var item = new LineText(doc) { Page = page, X = x, Y = y, TextValue = value };
                item.FontStyle.FontName = "Arial";
                item.FontStyle.Size = h;
            };
            line(20, 5, x1, 5, .65);
            line(x1, 5, x1, 292, .65);
            line(x1, 292, 20, 292, .65);
            line(20, 292, 20, 5, .65);
            line(x0, y0, x0, y1, .65);
            line(x0, y1, x1, y1, .65);
            line(x0 + 65, y0, x0 + 65, y1, .65);
            line(x0 + 135, y0, x0 + 135, y1 - 15, .65);
            line(x0 + 65, y1 - 15, x1, y1 - 15, .65);
            line(x0 + 65, y0 + 15, x1, y0 + 15, .65);
            line(x0 + 135, y0 + 30, x1, y0 + 30, .65);
            line(x0 + 150, y0 + 30, x0 + 150, y1 - 15, .35);
            line(x0 + 165, y0 + 30, x0 + 165, y1 - 15, .35);
            for (int i = 1; i < 11; i++)
                line(x0, y0 + i * 5, x0 + 65, y0 + i * 5, .25);
            line(x0 + 17, y0, x0 + 17, y1, .25);
            foreach (double x in new[] { x0 + 45, x0 + 55 })
                line(x, 35, x, y1, .25);
            line(x0 + 158, y0 + 15, x0 + 158, y0 + 30, .35);
            label(x0 + 2, 54.5, 2.45, "Изм.");
            label(x0 + 19, 54.5, 2.45, "№ докум.");
            label(x0 + 46, 54.5, 2.2, "Подп.");
            label(x0 + 56, 54.5, 2.2, "Дата");
            label(x0 + 2, 34.5, 2.35, "Разраб.");
            label(x0 + 19, 34.5, 2.4, course.author);
            label(x0 + 2, 29.5, 2.35, "Пров.");
            label(x0 + 2, 19.5, 2.35, "Н. контр.");
            label(x0 + 2, 14.5, 2.35, "Утв.");
            label(x0 + 69, 53, 4, course.designation);
            label(x0 + 69, 33, title.Length > 31 ? 2.65 : 3.25, title);
            label(x0 + 70, 11, 3.05, part == null ? "" : part.material);
            label(x0 + 136, 41, 2.3, "Лит.");
            label(x0 + 151, 41, 2.3, "Масса");
            label(x0 + 167, 44.5, 2.3, "Масштаб");
            label(x0 + 170, 38.5, 2.7, scale >= 1 ? scale.ToString("G", CultureInfo.InvariantCulture) + ":1" :
                "1:" + (1 / scale).ToString("G", CultureInfo.InvariantCulture));
            label(x0 + 136, 29, 2.4, "Лист");
            label(x0 + 151, 24, 3, "1");
            label(x0 + 160, 29, 2.4, "Листов");
            label(x0 + 177, 24, 3, "1");
            label(x0 + 137, 16, 3.1, "МИЭМ НИУ ВШЭ");
            label(x0 + 137, 10.5, 2.65, course.group);
            label(29, 278, 3.3, title);
            label(100, 262, 2.8, "Вид спереди");
            label(297, 273, 2.8, "Вид сверху");
            label(100, 165, 2.8, "Вид снизу");
            label(297, 172, 2.8, "Изометрия");
            label(29, 32, 2.9, assembly != null ? "Монтаж и контрольные зазоры — см. описание работы." : "Размеры в мм.");
            if (assembly != null) label(29, 26, 2.9, assembly.drawing_note);
            if (part != null)
            {
                label(29, 26, 2.9, part.drawing_note);
                if (part.marking != null)
                    label(29, 20, 2.9, "Рельефная маркировка: " + part.marking.value);
            }
        }

        private static FreeNode SheetPoint(Document doc, Page page, double x, double y)
        {
            return new FreeNode(doc, x, y) { Page = page };
        }

        private static void SetSheetDimension(Document doc, Page page, LinearDimension dim, double x, double y,
            double u, double v, DimensionAlignType align, double lineX, double lineY)
        {
            if (dim == null) dim = new LinearDimension(doc) { Page = page };
            dim.SetTwoNodes(SheetPoint(doc, page, x, y), SheetPoint(doc, page, u, v), align);
            dim.SetOffsets(SheetPoint(doc, page, lineX, lineY), 0, null, 0, null, 0);
        }

        internal static int FinishCourseSheets(string folder, string note)
        {
            string directory = Path.Combine(folder, "Чертежи");
            string main = Path.Combine(folder, "Сборка платы и корпуса.grs");
            if (!File.Exists(main) || !Directory.Exists(directory))
                throw new IOException("Не найден комплект Сборочный чертеж.");
            int count = 0;
            foreach (string path in Directory.GetFiles(directory, "*.grs"))
            {
                var existing = new HashSet<Document>();
                foreach (var active in Cad.Documents) existing.Add(active);
                var doc = Cad.OpenDocument(path, new OpenDocumentOptions
                    { Visible = true, ForceNewObject = true, ThrowOnError = true });
                if (doc == null || existing.Contains(doc) || doc.IsReadOnly)
                    throw new IOException("Лист не открыт отдельно для редактирования: " + path);
                bool changed = false;
                try
                {
                    var page = doc.GetPages().First(p => p.PageType == PageType.Normal);
                    var lines = doc.GetObjects().OfType<SegmentOutline>().ToArray();
                    var nodes = lines
                        .SelectMany(l => new[] { l.StartNode as FreeNode, l.EndNode as FreeNode })
                        .Where(n => n != null && n.Page == page && n.X.Value < 0 && n.Y.Value < 0).Distinct().ToArray();
                    var labels = doc.GetObjects().OfType<LineText>().ToArray();
                    bool mainSheet = Path.GetFileName(path).StartsWith("00-", StringComparison.Ordinal);
                    bool boardSheet = string.Equals(Path.GetFileNameWithoutExtension(path), "Plata-PCB", StringComparison.Ordinal);
                    bool oldLayout = labels.Any(t => t.TextValue == "Масштаб" && t.Y.Value < 44.5);
                    doc.BeginChanges("Уточнение рамки и размеров");
                    foreach (var node in nodes)
                    {
                        node.X = -node.X.Value;
                        node.Y = -node.Y.Value;
                        changed = true;
                    }
                    foreach (var label in labels.Where(t => t.TextValue.Contains("⌀")))
                    {
                        label.TextValue = label.TextValue.Replace("⌀", "диам. ");
                        changed = true;
                    }
                    double topLabelY = boardSheet ? 280 : 273;
                    foreach (var label in labels.Where(t => t.TextValue == "Вид сверху" && t.Y.Value < topLabelY))
                    {
                        label.Y = topLabelY;
                        changed = true;
                    }
                    foreach (var line in lines)
                    {
                        var start = line.StartNode as FreeNode;
                        var end = line.EndNode as FreeNode;
                        if (start != null && end != null && start.Page == page && start.X.Value == end.X.Value &&
                            (start.X.Value == 275 || start.X.Value == 285) && start.Y.Value == 5 && end.Y.Value == 60)
                        {
                            start.Y = 35;
                            changed = true;
                        }
                    }
                    foreach (var label in labels)
                    {
                        double x = label.X.Value;
                        double y = label.Y.Value;
                        if ((x >= 232 && x <= 286 && (y == 52 || y == 32 || y == 27 || y == 17 || y == 12)) ||
                            x == 367 && y == 8)
                        {
                            label.Y = y + 2.5;
                            changed = true;
                        }
                        if (x == 397 && label.TextValue == "Масштаб" && y < 44.5)
                        {
                            label.Y = 44.5;
                            changed = true;
                        }
                        if (x == 400 && y != 38.5)
                        {
                            label.Y = 38.5;
                            label.FontStyle.Size = 2.7;
                            changed = true;
                        }
                        if (label.TextValue == "МИЭМ НИУ ВШЭ" && y < 16)
                        {
                            label.Y = 16;
                            changed = true;
                        }
                        if (label.TextValue == "Изометрия" && y == 165)
                        {
                            var isometric = doc.GetObjects().OfType<SimpleDrawingProjection>().Single(p =>
                                p.BoundRect.Left + p.BoundRect.Right > 420 &&
                                p.BoundRect.Bottom + p.BoundRect.Top < 335);
                            isometric.SetTiePoint(313, 116);
                            label.Y = 172;
                            changed = true;
                        }
                    }
                    var dims = doc.GetObjects().OfType<LinearDimension>().ToArray();
                    if (boardSheet && (dims.Length == 0 || dims.Length == 5 && oldLayout))
                    {
                        var h = DimensionAlignType.Horizontal;
                        var v = DimensionAlignType.Vertical;
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(0), 263, 253, 363, 253, h, 313, 269);
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(1), 363, 183, 363, 253, v, 377, 218);
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(2), 162, 217.2, 162, 218.8, v, 172, 218);
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(3), 272.4, 248.86, 349, 248.86, h, 310.7, 259);
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(4), 272.4, 187.14, 272.4, 248.86, v, 252, 218);
                        changed = true;
                    }
                    if (mainSheet && (dims.Length == 0 || dims.Length == 3 && oldLayout))
                    {
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(0), 54.1, 203.925, 169.9, 203.925,
                            DimensionAlignType.Horizontal, 112, 192);
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(1), 169.9, 203.925, 169.9, 232.075,
                            DimensionAlignType.Vertical, 182, 218);
                        SetSheetDimension(doc, page, dims.ElementAtOrDefault(2), 370.9, 176.1, 370.9, 259.9,
                            DimensionAlignType.Vertical, 383, 218);
                        changed = true;
                    }
                    if (mainSheet && !string.IsNullOrWhiteSpace(note) && !labels.Any(t => t.TextValue == note))
                    {
                        var item = new LineText(doc) { Page = page, X = 29, Y = 42, TextValue = note };
                        item.FontStyle.FontName = "Arial";
                        item.FontStyle.Size = 3.15;
                        changed = true;
                    }
                    if (changed)
                    {
                        Commit(doc, path);
                        if (!doc.Save()) throw new IOException("Не сохранён лист: " + path);
                    }
                }
                finally
                {
                    if (doc.IsChanging()) doc.CancelChanges();
                    doc.Close();
                }
                ExportSheetPdf(path);
                count++;
            }
            return count;
        }

        private static void ApplyColorView(View3D view, bool showEdges = true)
        {
            view.Activate();
            var parameters = view.GetParameters();
            parameters.DrawStyle.CurrentStyle = View3D.DrawStyle.Style.Shading;
            parameters.DrawStyle.ShadingOptions.ShowEdges = showEdges;
            parameters.ShowConstructions = false;
            parameters.ShowLCS = false;
            view.SetParameters(parameters);
        }

        private static MaterialParameter SurfaceMaterial(Document doc, string name, string color)
        {
            var rgb = ColorTranslator(color);
            var parameters = new MaterialParameters { Name = name, DiffuseColor2 = rgb, AmbientColor2 = rgb };
            return new MaterialParameter(new Material(doc, parameters));
        }

        private static void ApplyBodyAppearance(Document doc, PartInput part, string path)
        {
            bool separate = part.features.Any(f => !string.IsNullOrEmpty(f.body));
            var colors = separate ? part.features.Where(f => f.op == "add").GroupBy(f => f.body)
                .ToDictionary(g => g.Key, g => g.First().color ?? part.color, StringComparer.Ordinal) :
                new Dictionary<string, string>(StringComparer.Ordinal) { { part.name, part.color } };
            if (separate && part.marking != null)
            {
                colors["Маркировка"] = "#F8EDD5";
                colors[part.marking.value] = "#F8EDD5";
            }
            if (part.artwork != null)
                foreach (var mark in part.artwork)
                    colors["Шелкография " + mark.value] = "#ECE6D4";
            doc.BeginChanges("Материалы и цвета окончательных тел");
            var materials = new Dictionary<string, MaterialParameter>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in Document3D.GetOperations(doc).Where(o => o.TopLevel))
            {
                string color;
                if (!colors.TryGetValue(op.Name, out color) || color == null) continue;
                MaterialParameter parameter;
                if (!materials.TryGetValue(color, out parameter))
                    materials.Add(color, parameter = SurfaceMaterial(doc, op.Name, color));
                int index = TFlex.Drawing.StandardColors.IndexFromColor(ColorTranslator(color));
                ColorOperation(op, parameter, index);
            }
            Commit(doc, path);
        }

        private static void ColorOperation(Operation op, MaterialParameter parameter, int index)
        {
            op.Material = parameter;
            op.CoatingMaterial = parameter;
            op.Color = index;
            var body = op.Body;
            if (body == null) return;
            body.UseBodyAttributes = true;
            body.UseColorFromSource = false;
            body.Color = index;
            body.UseMaterialFromSource = false;
            body.Material = parameter;
            body.UseCoatingMaterialFromSource = false;
            body.CoatingMaterial = parameter;
        }

        private static void ExportSheetPdf(string path)
        {
            var doc = Cad.OpenDocument(path, new OpenDocumentOptions
                { ReadOnly = true, Visible = true, ForceNewObject = true, ThrowOnError = true,
                    FileLinksRefreshMode = Cad.FileLinksRefreshMode.AutoRefresh });
            if (doc == null) throw new IOException("Не удалось открыть для PDF: " + path);
            try
            {
                var exporter = new ExportToPDF(doc) { IsSelectPagesDialogEnabled = false, OpenExportFile = false,
                    Monochrome = true, ConvertToRaster = false, Export3DModel = false };
                string pdf = Path.ChangeExtension(path, ".pdf");
                if (!exporter.Export(pdf) || !File.Exists(pdf) || new FileInfo(pdf).Length == 0)
                    throw new IOException("T-FLEX не записал PDF: " + pdf);
            }
            finally { doc.Close(); }
        }

        private static string RelativeLink(string documentPath, string target)
        {
            var origin = new Uri(Path.GetDirectoryName(documentPath) + Path.DirectorySeparatorChar);
            return Uri.UnescapeDataString(origin.MakeRelativeUri(new Uri(target)).ToString()).Replace('/', '\\');
        }

        private static void SetRelativeLink(FileLink link, string fullPath, string relativePath)
        {
            if (link == null || link.IsEmpty || link.IsEmbedded)
                throw new IOException("Не создана внешняя ссылка на " + fullPath);
            if (Path.IsPathRooted(link.FilePath))
                link.FilePath = relativePath;
            string resolved = link.FullFilePath;
            if (string.IsNullOrEmpty(resolved) ||
                !string.Equals(Path.GetFullPath(resolved), Path.GetFullPath(fullPath), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Не удалось привязать " + relativePath + " к " + fullPath);
        }

        private static void CreateDocument(string path, bool is3D, Action<Document> build, Action<Document> check,
            Action beforeRebuild = null, string prototype = null)
        {
            if (prototype != null && (!Path.IsPathRooted(prototype) || !File.Exists(prototype)))
                throw new IOException("Недоступен чистый прототип: " + prototype);
            var doc = Cad.NewDocument(new NewDocumentOptions
                { Use3DPrototype = is3D, Visible = true, ThrowOnError = true, PrototypeFileName = prototype });
            if (doc == null) throw new IOException("Не удалось создать документ: " + path);
            try
            {
                // Save first so CAD can resolve links relative to the document directory.
                if (!doc.SaveAs(path)) throw new IOException("Не удалось создать " + path);
                doc.BeginChanges("Модели и чертежи PCB");
                build(doc);
                if (is3D)
                    foreach (var plane in Document3D.GetWorkplanes(doc)) plane.ShowOn3D = false;
                if (beforeRebuild != null) beforeRebuild();
                Commit(doc, path);
                check(doc);
                var view = doc.Views.OfType<View3D>().FirstOrDefault();
                if (view != null && is3D)
                {
                    if (prototype != null) ApplyColorView(view);
                    view.ZoomAll();
                }
                if (!doc.Save()) throw new IOException("Не удалось сохранить " + path);
            }
            finally
            {
                if (doc.IsChanging()) doc.CancelChanges();
                doc.Close();
            }
        }

        private static void Commit(Document doc, string path)
        {
            var result = doc.EndChanges(new EndChangesOptions
                { Regenerate = true, Unconditionally = false, ShowLastErrorDialog = false });
            if (result == ChangesResult.OK) return;
            var diagnostics = doc.Diagnostics.Select(d => new { d.Type, d.Message, Operation = d.Object as Operation }).ToArray();
            var failure = new InvalidOperationException(path + ": " + result + " — " +
                string.Join(" / ", diagnostics.Select(d => d.Message)));
            var item = diagnostics.FirstOrDefault(d => d.Operation != null &&
                d.Type.ToString().IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0);
            if (item != null) failure.Data["cad_operation"] = item.Operation.Name;
            throw failure;
        }

        private static string Grs(string dir, string id) { return Path.Combine(dir, id + ".grs"); }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }

        private static void Numbers(double[] values, int count, string message)
        {
            Require(values != null && values.Length == count &&
                values.All(v => !double.IsNaN(v) && !double.IsInfinity(v)), message);
        }

        private static void Identity(string id, string name, double scale, HashSet<string> ids)
        {
            Require(id != null && System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[A-Za-z][A-Za-z0-9_-]{0,62}\z") &&
                !System.Text.RegularExpressions.Regex.IsMatch(id, @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase) && ids.Add(id),
                "Требуется уникальный файловый ID: " + id);
            Require(!string.IsNullOrWhiteSpace(name) && scale > 0 && !double.IsInfinity(scale),
                "Требуются имя и положительный масштаб: " + id);
        }

        internal static void ValidatePart(PartInput part, HashSet<string> ids)
        {
            Require(part != null, "Пустая запись детали.");
            Identity(part.id, part.name, part.scale, ids);
            Require(!string.IsNullOrWhiteSpace(part.source) &&
                new[] { "pcb", "component", "resistor", "case", "mount" }.Contains(part.kind) &&
                (part.kind != "pcb" || !string.IsNullOrWhiteSpace(part.revision)) &&
                part.features != null && part.features.Length > 0, "Неполная запись детали: " + part.id);
            for (int i = 0; i < part.features.Length; i++)
            {
                var f = part.features[i];
                string where = part.id + ", операция " + (i + 1);
                Require(f != null && !string.IsNullOrWhiteSpace(f.name) &&
                    (f.op == "add" || (i > 0 && f.op == "cut")), where);
                Numbers(f.z, 2, where + ": диапазон Z.");
                Require(f.z[1] > f.z[0], where + ": Z должны возрастать.");
                if (f.circle != null)
                {
                    Numbers(f.circle, 3, where + ": окружность.");
                    Require(f.circle[2] > 0 && f.start == null && f.edges == null, where);
                    continue;
                }
                Numbers(f.start, 2, where + ": начальная точка.");
                Require(f.edges != null && f.edges.Length >= 2, where + ": нужен замкнутый контур.");
                foreach (var edge in f.edges)
                {
                    Require(edge != null && (edge.Length == 2 || edge.Length == 4), where + ": отрезок или дуга.");
                    Numbers(edge, edge.Length, where + ": координаты ребра.");
                }
                Require(f.edges.Last()[0] == f.start[0] && f.edges.Last()[1] == f.start[1],
                    where + ": последняя точка должна совпадать с первой.");
            }
            Require(part.kind != "resistor" || part.marking != null, "Укажите маркировку: " + part.id);
            if (part.marking == null) return;
            Numbers(part.marking.at, 3, part.id + ": координаты маркировки.");
            Numbers(new[] { part.marking.size, part.marking.relief }, 2, part.id + ": размеры маркировки.");
            Require(!string.IsNullOrWhiteSpace(part.marking.value) && part.marking.size > 0 &&
                part.marking.relief > 0, "Укажите текст, высоту и рельеф: " + part.id);
        }

        internal static void Validate(ProjectInput project)
        {
            Require(project != null && !string.IsNullOrWhiteSpace(project.variant) &&
                project.parts != null && project.parts.Length > 0 && project.assemblies != null &&
                project.assemblies.Length > 0, "Укажите вариант, детали и сборки.");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in project.parts) ValidatePart(part, ids);
            var parts = project.parts.ToDictionary(p => p.id, StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assembly in project.assemblies)
            {
                Require(assembly != null, "Пустая запись сборки.");
                Identity(assembly.id, assembly.name, assembly.scale, ids);
                Require(assembly.instances != null && assembly.instances.Length > 0, "Пустая сборка: " + assembly.id);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in assembly.instances)
                {
                    Require(item != null && !string.IsNullOrWhiteSpace(item.name) && names.Add(item.name) &&
                        item.part != null && parts.ContainsKey(item.part), "Проверьте экземпляры в " + assembly.id);
                    Numbers(item.at, 3, item.name + ": позиция.");
                    Numbers(new[] { item.angle }, 1, item.name + ": угол.");
                    used.Add(item.part);
                }
                Require(assembly.instances.Any(i => parts[i.part].kind == "pcb") &&
                    (assembly.pcb_only && project.course != null || assembly.instances.Any(i => parts[i.part].kind == "case")),
                    "В составе сборки нужны плата и корпус: " + assembly.id);
                foreach (var pair in assembly.clearances ?? new string[0][])
                    Require(pair != null && pair.Length == 2 && names.Contains(pair[0]) &&
                        names.Contains(pair[1]) && !string.Equals(pair[0], pair[1], StringComparison.OrdinalIgnoreCase),
                        "Для измерения зазора укажите два разных экземпляра: " + assembly.id);
            }
            Require(used.Count == parts.Count, "У каждой детали должен быть хотя бы один экземпляр.");
            if (project.course != null)
                Require(project.assemblies.Count(a => !a.pcb_only) == 1, "Комплект курса требует одну главную сборку.");
        }

        public sealed class ProjectInput
        {
            public string student { get; set; }
            public string variant { get; set; }
            public PartInput[] parts { get; set; }
            public AssemblyInput[] assemblies { get; set; }
            public CourseInput course { get; set; }
            public HistoryPrototypes history { get; set; }
        }

        public sealed class HistoryPrototypes
        {
            public string model { get; set; }
            public string drawing { get; set; }
        }

        public sealed class CourseInput
        {
            public string author { get; set; }
            public string group { get; set; }
            public string designation { get; set; }
        }

        public sealed class PartInput
        {
            public string id { get; set; }
            public string name { get; set; }
            public string kind { get; set; }
            public string revision { get; set; }
            public string source { get; set; }
            public double scale { get; set; }
            public FeatureInput[] features { get; set; }
            public MarkingInput marking { get; set; }
            public MarkingInput[] artwork { get; set; }
            public string color { get; set; }
            public string material { get; set; }
            public string drawing_note { get; set; }
        }

        public sealed class FeatureInput
        {
            public string body { get; set; }
            public string color { get; set; }
            public string axis { get; set; }
            public string name { get; set; }
            public string op { get; set; }
            public double[] z { get; set; }
            public double[] circle { get; set; }
            public double[] start { get; set; }
            public double[][] edges { get; set; }
        }

        public sealed class MarkingInput
        {
            public string value { get; set; }
            public double[] at { get; set; }
            public double size { get; set; }
            public double relief { get; set; }
            public double angle { get; set; }
        }

        public sealed class AssemblyInput
        {
            public string id { get; set; }
            public string name { get; set; }
            public double scale { get; set; }
            public PlacementInput[] instances { get; set; }
            public string[][] clearances { get; set; }
            public bool pcb_only { get; set; }
            public string drawing_note { get; set; }
        }

        public sealed class PlacementInput
        {
            public string part { get; set; }
            public string name { get; set; }
            public double[] at { get; set; }
            public double angle { get; set; }
            public bool bottom { get; set; }
        }
    }
}

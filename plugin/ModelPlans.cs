using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Project = PcbHomework.BuildPcbProject;

namespace TFlexMcp
{
    internal static class ModelPlans
    {
        public static object Execute(Dictionary<string, object> request, string cadVersion)
        {
            object folder, raw;
            request.TryGetValue("output_dir", out folder);
            if (!CadOperations.IsAbsoluteLocalPath(folder as string))
                throw new CadError("invalid_argument", "output_dir must be an absolute local path.");
            if (!request.TryGetValue("plan", out raw))
                throw new CadError("invalid_plan", "A validated model plan is required.");

            var serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 40 };
            ModelPlan plan;
            Project.PartInput part = null;
            try
            {
                plan = serializer.ConvertToType<ModelPlan>(raw);
                if (plan == null || plan.units != "mm")
                    throw new InvalidDataException("Model plan units must be mm (angles are degrees).");
                switch (plan.kind)
                {
                    case "pcb":
                        Project.Validate(plan.project);
                        break;
                    case "profile_part":
                        part = ValidateProfilePart(plan);
                        break;
                    default:
                        throw new InvalidDataException("Unsupported model plan kind.");
                }
            }
            catch (InvalidDataException ex)
            {
                throw new CadError("invalid_plan", ex.Message);
            }
            catch (ArgumentException ex)
            {
                throw new CadError("invalid_plan", ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                throw new CadError("invalid_plan", ex.Message);
            }

            string root = Project.NewOutput(Path.GetFullPath((string)folder), part == null ? "PCB" : "model");
            string log = Path.Combine(root, "Построение.log");
            string stage = "create_output";
            var timer = Stopwatch.StartNew();
            try
            {
                Directory.CreateDirectory(root);
                var encoding = new UTF8Encoding(true);
                File.WriteAllText(Path.Combine(root, "План.json"), serializer.Serialize(raw), encoding);
                File.WriteAllText(log, "T-FLEX CAD " + cadVersion + Environment.NewLine, encoding);
                Action<string> progress = step => stage = step;
                if (part != null)
                {
                    string path = Path.Combine(root, part.id + ".grs");
                    stage = "part/" + part.id;
                    var bounds = Project.CreatePart(part, path, progress);
                    return new { status = "ok", elapsed_ms = timer.ElapsedMilliseconds, cad_version = cadVersion,
                        output_dir = root, path, log, z_bounds_mm = bounds };
                }

                string package = plan.project.course == null ? root : Path.Combine(root,
                    plan.project.history == null ? "Сборочный чертеж" : "Комплект");
                var checks = Project.Run(plan.project, package, progress);
                long buildMs = timer.ElapsedMilliseconds;
                stage = "reopen_and_check_links";
                int count = Project.CheckDirectory(package, progress);
                File.AppendAllText(log, "Повторно открыто GRS: " + count + Environment.NewLine);
                string models = Project.ModelsFolder(package, plan.project);
                string drawings = Project.DrawingsFolder(package, plan.project);
                return new { status = "ok", elapsed_ms = timer.ElapsedMilliseconds, build_ms = buildMs, cad_version = cadVersion,
                    output_dir = root, log, demo = string.Equals(plan.project.variant, "DEMO", StringComparison.OrdinalIgnoreCase),
                    grs_checked = count, external_links_checked = true, models, drawings, package,
                    assemblies = plan.project.assemblies.Select(a => Project.AssemblyPath(package, plan.project, a)).ToArray(),
                    report = Path.Combine(package, "Описание_работы.txt"),
                    pcb_thicknesses_mm = plan.project.parts.Where(p => p.kind == "pcb")
                        .Select(p => new { id = p.id, thickness = p.features[0].z[1] - p.features[0].z[0] }).ToArray(),
                    checks };
            }
            catch (Exception ex)
            {
                string cadOperation = null;
                for (var cause = ex; cause != null && cadOperation == null; cause = cause.InnerException)
                    cadOperation = cause.Data["cad_operation"] as string;
                string savedLog = null;
                try
                {
                    File.AppendAllText(log, stage + Environment.NewLine + ex + Environment.NewLine);
                    savedLog = log;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw new CadError("model_plan_failed", "T-FLEX stopped at " + stage + ".",
                    new { status = "failed", operation = stage, cad_operation = cadOperation, elapsed_ms = timer.ElapsedMilliseconds,
                        output_dir = root, log = savedLog });
            }
        }

        private static Project.PartInput ValidateProfilePart(ModelPlan plan)
        {
            if (plan.operations == null || plan.operations.Length == 0 || plan.operations.Length > 200)
                throw new InvalidDataException("A profile part needs 1–200 operations.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var features = new List<Project.FeatureInput>();
            string previous = null;
            foreach (var operation in plan.operations)
            {
                if (operation == null || string.IsNullOrWhiteSpace(operation.id) || !ids.Add(operation.id) ||
                    operation.@base != previous ||
                    !(operation.kind == "extrude_add" || previous != null && operation.kind == "extrude_cut"))
                    throw new InvalidDataException("Expected a unique operation, a supported extrusion, and the previous body as base.");
                features.Add(new Project.FeatureInput {
                    name = operation.id, op = operation.kind == "extrude_add" ? "add" : "cut",
                    z = operation.z, circle = operation.circle, start = operation.start, edges = operation.edges
                });
                previous = operation.id;
            }
            var part = new Project.PartInput { id = plan.id, name = plan.name, kind = "component",
                source = plan.source, scale = 1, features = features.ToArray() };
            Project.ValidatePart(part, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return part;
        }
    }

    public sealed class ModelPlan
    {
        public string kind { get; set; }
        public string units { get; set; }
        public Project.ProjectInput project { get; set; }
        public string id { get; set; }
        public string name { get; set; }
        public string source { get; set; }
        public ProfileOperation[] operations { get; set; }
    }

    public sealed class ProfileOperation
    {
        public string id { get; set; }
        public string kind { get; set; }
        public string @base { get; set; }
        public double[] z { get; set; }
        public double[] circle { get; set; }
        public double[] start { get; set; }
        public double[][] edges { get; set; }
    }
}

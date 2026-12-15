using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace RhinoAIStudioDock.Mcp
{
    /// <summary>All Rhino tools exposed by the MAI-X MCP server.</summary>
    public sealed class RhinoTools : IToolHost
    {
        private sealed class Tool
        {
            public string Name;
            public string Description;
            public string Schema;
            public bool Mutates;
            public Func<RhinoDoc, JsonObject, JsonObject> Run;
        }

        private readonly uint _docSerial;
        private readonly Dictionary<string, Tool> _tools = new Dictionary<string, Tool>();
        private readonly SemaphoreSlim _oneAtATime = new SemaphoreSlim(1, 1);
        private static readonly TimeSpan UiTimeout = TimeSpan.FromMinutes(5);

        public string Instructions =>
            "MAI-X Rhino MCP server. All tools act on one pinned Rhino document. " +
            "Coordinates are [x,y,z] in the document's model units (see get_document_info). " +
            "Every edit is a separate undo step. Prefer the dedicated tools; use run_python or " +
            "run_rhino_command for anything they do not cover. Use capture_viewport to check your work.";

        public RhinoTools(uint docSerial)
        {
            _docSerial = docSerial;
            RegisterReadTools();
            RegisterCreateTools();
            RegisterEditTools();
            RegisterScriptTools();
            RegisterViewTools();
        }

        // ------------------------------------------------------------------ IToolHost

        public JsonArray ListTools()
        {
            var list = new JsonArray();
            foreach (var t in _tools.Values)
            {
                list.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["inputSchema"] = JsonNode.Parse(t.Schema),
                    ["annotations"] = new JsonObject
                    {
                        ["readOnlyHint"] = !t.Mutates,
                        ["destructiveHint"] = t.Mutates
                    }
                });
            }
            return list;
        }

        public bool HasTool(string name) => name != null && _tools.ContainsKey(name);

        public JsonObject CallTool(string name, JsonObject args)
        {
            var tool = _tools[name];
            if (!_oneAtATime.Wait(UiTimeout))
                return ErrorResult("Another Rhino tool call is still running.");
            try
            {
                return OnUi(() =>
                {
                    var doc = RhinoDoc.FromRuntimeSerialNumber(_docSerial);
                    if (doc == null)
                        throw new InvalidOperationException("The pinned Rhino document is closed. Click Connect MCP in MAI-X again.");

                    uint undo = tool.Mutates ? doc.BeginUndoRecord("MAI-X: " + tool.Name) : 0;
                    try
                    {
                        return tool.Run(doc, args);
                    }
                    finally
                    {
                        if (undo != 0) doc.EndUndoRecord(undo);
                        if (tool.Mutates) doc.Views.Redraw();
                    }
                });
            }
            catch (Exception ex)
            {
                return ErrorResult(ex.InnerException?.Message ?? ex.Message);
            }
            finally
            {
                _oneAtATime.Release();
            }
        }

        // Rhino's document must only be touched on its UI thread.
        private static T OnUi<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                try { tcs.TrySetResult(work()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }));
            if (!tcs.Task.Wait(UiTimeout))
                throw new TimeoutException("Rhino did not respond within 5 minutes.");
            return tcs.Task.Result;
        }

        private void Add(string name, bool mutates, string description, string schema,
            Func<RhinoDoc, JsonObject, JsonObject> run)
        {
            _tools[name] = new Tool { Name = name, Mutates = mutates, Description = description, Schema = schema, Run = run };
        }

        // ------------------------------------------------------------------ READ

        private void RegisterReadTools()
        {
            Add("get_document_info", false,
                "Document name, path, units, tolerances, object/layer counts and view names.",
                "{\"type\":\"object\",\"properties\":{}}",
                (doc, a) =>
                {
                    var info = new JsonObject
                    {
                        ["name"] = doc.Name ?? "Untitled",
                        ["path"] = doc.Path ?? "",
                        ["units"] = doc.ModelUnitSystem.ToString(),
                        ["absolute_tolerance"] = doc.ModelAbsoluteTolerance,
                        ["angle_tolerance_degrees"] = doc.ModelAngleToleranceDegrees,
                        ["object_count"] = doc.Objects.Count(o => !o.IsDeleted),
                        ["layer_count"] = doc.Layers.Count(l => !l.IsDeleted),
                        ["current_layer"] = doc.Layers.CurrentLayer?.FullPath,
                        ["views"] = new JsonArray(doc.Views.Select(v => (JsonNode)v.ActiveViewport.Name).ToArray()),
                        ["active_view"] = doc.Views.ActiveView?.ActiveViewport.Name
                    };
                    return JsonResult(info);
                });

            Add("list_objects", false,
                "List objects with id, name, type, layer and bounding box. Optional filters.",
                @"{""type"":""object"",""properties"":{
                    ""layer"":{""type"":""string"",""description"":""Full layer path, e.g. Walls::Exterior""},
                    ""type"":{""type"":""string"",""description"":""Brep, Extrusion, Curve, Mesh, SubD, Point, Surface...""},
                    ""name_contains"":{""type"":""string""},
                    ""selected_only"":{""type"":""boolean""},
                    ""limit"":{""type"":""integer"",""default"":200}}}",
                (doc, a) =>
                {
                    string layer = Str(a, "layer");
                    string type = Str(a, "type");
                    string nameContains = Str(a, "name_contains");
                    bool selectedOnly = Bool(a, "selected_only", false);
                    int limit = Int(a, "limit", 200);

                    var items = new JsonArray();
                    int total = 0;
                    foreach (var obj in doc.Objects.Where(o => !o.IsDeleted))
                    {
                        if (selectedOnly && obj.IsSelected(false) == 0) continue;
                        if (layer != null && !string.Equals(LayerPath(doc, obj), layer, StringComparison.OrdinalIgnoreCase)) continue;
                        if (type != null && !TypeName(obj).Contains(type, StringComparison.OrdinalIgnoreCase)) continue;
                        if (nameContains != null && (obj.Name ?? "").IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        total++;
                        if (items.Count < limit) items.Add(Summary(doc, obj));
                    }
                    return JsonResult(new JsonObject { ["total_matches"] = total, ["objects"] = items });
                });

            Add("get_object_info", false,
                "Detailed geometry info for objects: validity, solid, naked edges, faces, length, area, volume, user text.",
                @"{""type"":""object"",""properties"":{""ids"":{""type"":""array"",""items"":{""type"":""string""}}},""required"":[""ids""]}",
                (doc, a) =>
                {
                    var arr = new JsonArray();
                    foreach (var id in Ids(a, "ids"))
                    {
                        var obj = Find(doc, id);
                        var o = Summary(doc, obj);
                        var g = obj.Geometry;
                        o["is_valid"] = g.IsValid;
                        Brep brep = ToBrep(g);
                        if (brep != null)
                        {
                            o["faces"] = brep.Faces.Count;
                            o["edges"] = brep.Edges.Count;
                            o["naked_edges"] = brep.Edges.Count(e => e.Valence == EdgeAdjacency.Naked);
                            o["non_manifold_edges"] = brep.Edges.Count(e => e.Valence == EdgeAdjacency.NonManifold);
                            o["is_solid"] = brep.IsSolid;
                            var area = AreaMassProperties.Compute(brep);
                            if (area != null) o["area"] = Round(area.Area);
                            if (brep.IsSolid)
                            {
                                var vol = VolumeMassProperties.Compute(brep);
                                if (vol != null) { o["volume"] = Round(vol.Volume); o["centroid"] = Pt(vol.Centroid); }
                            }
                        }
                        if (g is Curve c)
                        {
                            o["length"] = Round(c.GetLength());
                            o["closed"] = c.IsClosed;
                            o["planar"] = c.IsPlanar(doc.ModelAbsoluteTolerance);
                            o["start"] = Pt(c.PointAtStart);
                            o["end"] = Pt(c.PointAtEnd);
                            o["degree"] = c.Degree;
                        }
                        if (g is Mesh m)
                        {
                            o["vertices"] = m.Vertices.Count;
                            o["mesh_faces"] = m.Faces.Count;
                            o["closed"] = m.IsClosed;
                        }
                        if (g is Rhino.Geometry.Point p) o["location"] = Pt(p.Location);
                        var userText = obj.Attributes.GetUserStrings();
                        if (userText != null && userText.Count > 0)
                        {
                            var ut = new JsonObject();
                            foreach (string k in userText.AllKeys) ut[k] = userText[k];
                            o["user_text"] = ut;
                        }
                        arr.Add(o);
                    }
                    return JsonResult(new JsonObject { ["objects"] = arr });
                });

            Add("list_layers", false,
                "All layers with full path, color, visibility, lock state and object count.",
                "{\"type\":\"object\",\"properties\":{}}",
                (doc, a) =>
                {
                    var arr = new JsonArray();
                    foreach (var layer in doc.Layers.Where(l => !l.IsDeleted))
                    {
                        arr.Add(new JsonObject
                        {
                            ["path"] = layer.FullPath,
                            ["color"] = Hex(layer.Color),
                            ["visible"] = layer.IsVisible,
                            ["locked"] = layer.IsLocked,
                            ["current"] = layer.Index == doc.Layers.CurrentLayerIndex,
                            ["object_count"] = doc.Objects.FindByLayer(layer)?.Length ?? 0
                        });
                    }
                    return JsonResult(new JsonObject { ["layers"] = arr });
                });

            Add("get_selection", false,
                "Objects currently selected by the user in Rhino.",
                "{\"type\":\"object\",\"properties\":{}}",
                (doc, a) =>
                {
                    var arr = new JsonArray();
                    foreach (var obj in doc.Objects.GetSelectedObjects(false, false))
                        arr.Add(Summary(doc, obj));
                    return JsonResult(new JsonObject { ["selected"] = arr });
                });
        }

        // ------------------------------------------------------------------ CREATE

        private const string AttrProps =
            @"""name"":{""type"":""string""},""layer"":{""type"":""string"",""description"":""Full layer path; created if missing""},""color"":{""type"":""string"",""description"":""#RRGGBB""}";

        private const string PointSchema = @"{""type"":""array"",""items"":{""type"":""number""},""minItems"":3,""maxItems"":3}";

        private void RegisterCreateTools()
        {
            Add("create_box", true,
                "Create a box solid from a corner point and size [dx,dy,dz].",
                @"{""type"":""object"",""properties"":{""corner"":" + PointSchema + @",""size"":" + PointSchema + "," + AttrProps + @"},""required"":[""corner"",""size""]}",
                (doc, a) =>
                {
                    var c = P(a, "corner");
                    var s = P(a, "size");
                    var box = new BoundingBox(new[] { c, c + new Vector3d(s.X, s.Y, s.Z) });
                    return Added(doc, a, doc.Objects.AddBrep(box.ToBrep(), Attr(doc, a)));
                });

            Add("create_sphere", true,
                "Create a sphere solid.",
                @"{""type"":""object"",""properties"":{""center"":" + PointSchema + @",""radius"":{""type"":""number""}," + AttrProps + @"},""required"":[""center"",""radius""]}",
                (doc, a) => Added(doc, a, doc.Objects.AddBrep(new Sphere(P(a, "center"), Num(a, "radius")).ToBrep(), Attr(doc, a))));

            Add("create_cylinder", true,
                "Create a closed cylinder. Axis defaults to world Z.",
                @"{""type"":""object"",""properties"":{""base"":" + PointSchema + @",""radius"":{""type"":""number""},""height"":{""type"":""number""},""axis"":" + PointSchema + "," + AttrProps + @"},""required"":[""base"",""radius"",""height""]}",
                (doc, a) =>
                {
                    var axis = a.ContainsKey("axis") ? V(a, "axis") : Vector3d.ZAxis;
                    var plane = new Plane(P(a, "base"), axis);
                    var cyl = new Cylinder(new Circle(plane, Num(a, "radius")), Num(a, "height"));
                    return Added(doc, a, doc.Objects.AddBrep(cyl.ToBrep(true, true), Attr(doc, a)));
                });

            Add("create_polyline", true,
                "Create a polyline through points. closed=true joins back to the first point.",
                @"{""type"":""object"",""properties"":{""points"":{""type"":""array"",""items"":" + PointSchema + @"},""closed"":{""type"":""boolean""}," + AttrProps + @"},""required"":[""points""]}",
                (doc, a) =>
                {
                    var pts = Points(a, "points");
                    if (Bool(a, "closed", false) && pts.Count > 2 && pts[0].DistanceTo(pts[^1]) > doc.ModelAbsoluteTolerance)
                        pts.Add(pts[0]);
                    return Added(doc, a, doc.Objects.AddPolyline(pts, Attr(doc, a)));
                });

            Add("create_curve", true,
                "Create a smooth interpolated curve through points.",
                @"{""type"":""object"",""properties"":{""points"":{""type"":""array"",""items"":" + PointSchema + @"},""degree"":{""type"":""integer"",""default"":3},""closed"":{""type"":""boolean""}," + AttrProps + @"},""required"":[""points""]}",
                (doc, a) =>
                {
                    var pts = Points(a, "points");
                    bool closed = Bool(a, "closed", false);
                    if (closed) pts.Add(pts[0]);
                    var curve = Curve.CreateInterpolatedCurve(pts, Int(a, "degree", 3),
                        closed ? CurveKnotStyle.ChordPeriodic : CurveKnotStyle.Chord);
                    if (curve == null) throw new InvalidOperationException("Could not create curve through these points.");
                    return Added(doc, a, doc.Objects.AddCurve(curve, Attr(doc, a)));
                });

            Add("create_circle", true,
                "Create a circle. Normal defaults to world Z.",
                @"{""type"":""object"",""properties"":{""center"":" + PointSchema + @",""radius"":{""type"":""number""},""normal"":" + PointSchema + "," + AttrProps + @"},""required"":[""center"",""radius""]}",
                (doc, a) =>
                {
                    var normal = a.ContainsKey("normal") ? V(a, "normal") : Vector3d.ZAxis;
                    var circle = new Circle(new Plane(P(a, "center"), normal), Num(a, "radius"));
                    return Added(doc, a, doc.Objects.AddCircle(circle, Attr(doc, a)));
                });

            Add("extrude_curve", true,
                "Extrude a curve along a vector. cap=true closes planar ends of closed curves into a solid.",
                @"{""type"":""object"",""properties"":{""curve_id"":{""type"":""string""},""vector"":" + PointSchema + @",""cap"":{""type"":""boolean"",""default"":true},""delete_input"":{""type"":""boolean"",""default"":false}," + AttrProps + @"},""required"":[""curve_id"",""vector""]}",
                (doc, a) =>
                {
                    var id = Guid.Parse(Str(a, "curve_id"));
                    var curve = Find(doc, id).Geometry as Curve
                        ?? throw new InvalidOperationException("Object is not a curve: " + id);
                    var srf = Surface.CreateExtrusion(curve, V(a, "vector"))
                        ?? throw new InvalidOperationException("Extrusion failed.");
                    Brep brep = srf.ToBrep();
                    if (Bool(a, "cap", true) && curve.IsClosed)
                        brep = brep.CapPlanarHoles(doc.ModelAbsoluteTolerance) ?? brep;
                    var newId = doc.Objects.AddBrep(brep, Attr(doc, a));
                    if (Bool(a, "delete_input", false)) doc.Objects.Delete(id, true);
                    return Added(doc, a, newId);
                });

            Add("boolean", true,
                "Boolean union, difference or intersection of solids. Difference/intersection: ids minus/with cutter_ids.",
                @"{""type"":""object"",""properties"":{
                    ""operation"":{""type"":""string"",""enum"":[""union"",""difference"",""intersection""]},
                    ""ids"":{""type"":""array"",""items"":{""type"":""string""}},
                    ""cutter_ids"":{""type"":""array"",""items"":{""type"":""string""}},
                    ""delete_input"":{""type"":""boolean"",""default"":true}},
                    ""required"":[""operation"",""ids""]}",
                (doc, a) =>
                {
                    string op = Str(a, "operation");
                    var ids = Ids(a, "ids");
                    var cutterIds = a.ContainsKey("cutter_ids") ? Ids(a, "cutter_ids") : new List<Guid>();
                    var first = ids.Select(i => ToBrep(Find(doc, i).Geometry) ?? throw new InvalidOperationException("Not a solid/surface: " + i)).ToList();
                    var second = cutterIds.Select(i => ToBrep(Find(doc, i).Geometry) ?? throw new InvalidOperationException("Not a solid/surface: " + i)).ToList();
                    double tol = doc.ModelAbsoluteTolerance;

                    Brep[] result = op switch
                    {
                        "union" => Brep.CreateBooleanUnion(first.Concat(second), tol),
                        "difference" => Brep.CreateBooleanDifference(first, second, tol),
                        "intersection" => Brep.CreateBooleanIntersection(first, second, tol),
                        _ => throw new ArgumentException("operation must be union, difference or intersection")
                    };
                    if (result == null || result.Length == 0)
                        throw new InvalidOperationException("Boolean " + op + " failed. Check that inputs are closed solids that overlap.");

                    var attr = Find(doc, ids[0]).Attributes.Duplicate();
                    var newIds = result.Select(b => doc.Objects.AddBrep(b, attr)).ToList();
                    if (Bool(a, "delete_input", true))
                        foreach (var i in ids.Concat(cutterIds)) doc.Objects.Delete(i, true);
                    return JsonResult(new JsonObject { ["created"] = GuidArray(newIds) });
                });
        }

        // ------------------------------------------------------------------ EDIT

        private void RegisterEditTools()
        {
            Add("transform_objects", true,
                "Move, rotate and/or scale objects (applied in that order). copy=true keeps the originals.",
                @"{""type"":""object"",""properties"":{
                    ""ids"":{""type"":""array"",""items"":{""type"":""string""}},
                    ""move"":" + PointSchema + @",
                    ""rotate"":{""type"":""object"",""properties"":{""angle_degrees"":{""type"":""number""},""center"":" + PointSchema + @",""axis"":" + PointSchema + @"},""required"":[""angle_degrees""]},
                    ""scale"":{""type"":""object"",""properties"":{""factor"":{""type"":""number""},""factors"":" + PointSchema + @",""center"":" + PointSchema + @"}},
                    ""copy"":{""type"":""boolean"",""default"":false}},
                    ""required"":[""ids""]}",
                (doc, a) =>
                {
                    var xform = Transform.Identity;
                    if (a.ContainsKey("move")) xform = Transform.Translation(V(a, "move")) * xform;
                    if (a["rotate"] is JsonObject r)
                    {
                        var center = r.ContainsKey("center") ? P(r, "center") : Point3d.Origin;
                        var axis = r.ContainsKey("axis") ? V(r, "axis") : Vector3d.ZAxis;
                        xform = Transform.Rotation(RhinoMath.ToRadians(Num(r, "angle_degrees")), axis, center) * xform;
                    }
                    if (a["scale"] is JsonObject s)
                    {
                        var center = s.ContainsKey("center") ? P(s, "center") : Point3d.Origin;
                        if (s.ContainsKey("factors"))
                        {
                            var f = V(s, "factors");
                            xform = Transform.Scale(new Plane(center, Vector3d.ZAxis), f.X, f.Y, f.Z) * xform;
                        }
                        else xform = Transform.Scale(center, Num(s, "factor")) * xform;
                    }
                    bool copy = Bool(a, "copy", false);
                    var results = new JsonArray();
                    foreach (var id in Ids(a, "ids"))
                    {
                        Find(doc, id);
                        var newId = doc.Objects.Transform(id, xform, !copy);
                        if (newId == Guid.Empty) throw new InvalidOperationException("Transform failed for " + id);
                        results.Add(newId.ToString());
                    }
                    return JsonResult(new JsonObject { [copy ? "copies" : "ids"] = results });
                });

            Add("delete_objects", true,
                "Delete objects by id.",
                @"{""type"":""object"",""properties"":{""ids"":{""type"":""array"",""items"":{""type"":""string""}}},""required"":[""ids""]}",
                (doc, a) =>
                {
                    int n = Ids(a, "ids").Count(id => doc.Objects.Delete(id, true));
                    return JsonResult(new JsonObject { ["deleted"] = n });
                });

            Add("set_object_attributes", true,
                "Rename objects, move them to a layer (created if missing) and/or set their color.",
                @"{""type"":""object"",""properties"":{""ids"":{""type"":""array"",""items"":{""type"":""string""}}," + AttrProps + @"},""required"":[""ids""]}",
                (doc, a) =>
                {
                    int n = 0;
                    foreach (var id in Ids(a, "ids"))
                    {
                        var obj = Find(doc, id);
                        var attr = obj.Attributes.Duplicate();
                        ApplyAttr(doc, a, attr);
                        if (doc.Objects.ModifyAttributes(obj, attr, true)) n++;
                    }
                    return JsonResult(new JsonObject { ["modified"] = n });
                });

            Add("create_layer", true,
                "Create a layer (use :: for sub-layers). Optionally set color and make it current.",
                @"{""type"":""object"",""properties"":{""path"":{""type"":""string""},""color"":{""type"":""string""},""make_current"":{""type"":""boolean""}},""required"":[""path""]}",
                (doc, a) =>
                {
                    int index = EnsureLayer(doc, Str(a, "path"));
                    if (Str(a, "color") is string hex)
                    {
                        var layer = doc.Layers[index];
                        layer.Color = ParseColor(hex);
                        doc.Layers.Modify(layer, index, true);
                    }
                    if (Bool(a, "make_current", false)) doc.Layers.SetCurrentLayerIndex(index, true);
                    return JsonResult(new JsonObject { ["layer"] = doc.Layers[index].FullPath });
                });

            Add("select_objects", true,
                "Select objects in Rhino (clears the current selection first). Empty ids just clears it.",
                @"{""type"":""object"",""properties"":{""ids"":{""type"":""array"",""items"":{""type"":""string""}}}}",
                (doc, a) =>
                {
                    doc.Objects.UnselectAll();
                    int n = a.ContainsKey("ids") ? Ids(a, "ids").Count(id => doc.Objects.Select(id, true)) : 0;
                    return JsonResult(new JsonObject { ["selected"] = n });
                });
        }

        // ------------------------------------------------------------------ SCRIPTS

        private void RegisterScriptTools()
        {
            Add("run_python", true,
                "Run a Python script inside Rhino for anything the other tools cannot do. " +
                "Default engine is CPython 3 (Rhino 8): use 'import rhinoscriptsyntax as rs', 'import Rhino', " +
                "'Rhino.RhinoDoc.ActiveDoc'. print() output is returned. Returns ids of objects the script created. " +
                "engine='ironpython' runs IronPython 2.7 instead (variable 'doc' is available there).",
                @"{""type"":""object"",""properties"":{""code"":{""type"":""string""},""engine"":{""type"":""string"",""enum"":[""python3"",""ironpython""],""default"":""python3""}},""required"":[""code""]}",
                (doc, a) =>
                {
                    uint before = RhinoObject.NextRuntimeSerialNumber;
                    string code = Str(a, "code") ?? "";
                    var (output, error) = Str(a, "engine") == "ironpython"
                        ? RunIronPython(doc, code)
                        : RunPython3(code);
                    var result = new JsonObject
                    {
                        ["output"] = Clip(output),
                        ["created"] = GuidArray(NewObjects(doc, before))
                    };
                    if (!string.IsNullOrEmpty(error))
                    {
                        result["error"] = Clip(error);
                        return JsonResult(result, isError: true);
                    }
                    return JsonResult(result);
                });

            Add("run_rhino_command", true,
                "Run a Rhino command macro, e.g. '_-Loft ...' (use the dash form to avoid dialogs; " +
                "select inputs first with select_objects). Returns ids of objects the command created.",
                @"{""type"":""object"",""properties"":{""command"":{""type"":""string""}},""required"":[""command""]}",
                (doc, a) =>
                {
                    uint before = RhinoObject.NextRuntimeSerialNumber;
                    bool ok = RhinoApp.RunScript(Str(a, "command"), false);
                    return JsonResult(new JsonObject
                    {
                        ["success"] = ok,
                        ["created"] = GuidArray(NewObjects(doc, before))
                    }, isError: !ok);
                });
        }

        private static (string output, string error) RunPython3(string code)
        {
            string dir = Path.Combine(Path.GetTempPath(), "MAIX_mcp");
            Directory.CreateDirectory(dir);
            string token = Guid.NewGuid().ToString("N");
            string codePath = Path.Combine(dir, token + "_code.py");
            string resultPath = Path.Combine(dir, token + "_result.json");
            string runnerPath = Path.Combine(dir, token + "_run.py");

            File.WriteAllText(codePath, code, new UTF8Encoding(false));
            string runner =
                "#! python3\n" +
                "import sys, io, json, traceback\n" +
                "_maix_out = io.StringIO()\n" +
                "_maix_old = sys.stdout\n" +
                "sys.stdout = _maix_out\n" +
                "_maix_err = None\n" +
                "try:\n" +
                "    with open(r'" + codePath + "', encoding='utf-8') as _f:\n" +
                "        _maix_src = _f.read()\n" +
                "    exec(compile(_maix_src, 'maix_script', 'exec'), {'__name__': '__main__'})\n" +
                "except BaseException:\n" +
                "    _maix_err = traceback.format_exc()\n" +
                "finally:\n" +
                "    sys.stdout = _maix_old\n" +
                "with open(r'" + resultPath + "', 'w', encoding='utf-8') as _f:\n" +
                "    json.dump({'output': _maix_out.getvalue(), 'error': _maix_err}, _f)\n";
            File.WriteAllText(runnerPath, runner, new UTF8Encoding(false));

            try
            {
                RhinoApp.RunScript("_-RunPythonScript \"" + runnerPath + "\"", false);
                if (!File.Exists(resultPath))
                    return ("", "Python 3 script did not report back. Check Rhino 8's Python 3 is set up " +
                                "(open ScriptEditor once), or retry with engine='ironpython'.");
                var json = JsonNode.Parse(File.ReadAllText(resultPath));
                return (json?["output"]?.GetValue<string>() ?? "", json?["error"]?.GetValue<string>());
            }
            finally
            {
                foreach (var f in new[] { codePath, resultPath, runnerPath })
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }

        private static (string output, string error) RunIronPython(RhinoDoc doc, string code)
        {
            var script = Rhino.Runtime.PythonScript.Create()
                ?? throw new InvalidOperationException("IronPython is not available in this Rhino.");
            var sb = new StringBuilder();
            script.Output = s => sb.Append(s);
            script.SetVariable("doc", doc);
            try
            {
                script.ExecuteScript(code);
                return (sb.ToString(), null);
            }
            catch (Exception ex)
            {
                string msg = script.GetStackTraceFromException(ex);
                return (sb.ToString(), string.IsNullOrWhiteSpace(msg) ? ex.Message : msg);
            }
        }

        // ------------------------------------------------------------------ VIEWS

        private void RegisterViewTools()
        {
            Add("capture_viewport", false,
                "Capture a Rhino viewport as a PNG image so you can visually check the model. " +
                "Optionally zoom to everything (or to ids) and set a display mode just for the capture.",
                @"{""type"":""object"",""properties"":{
                    ""view"":{""type"":""string"",""description"":""Perspective, Top, Front, Right... default: active view""},
                    ""width"":{""type"":""integer"",""default"":1024},
                    ""height"":{""type"":""integer"",""default"":768},
                    ""zoom_extents"":{""type"":""boolean"",""default"":false},
                    ""zoom_to_ids"":{""type"":""array"",""items"":{""type"":""string""}},
                    ""display_mode"":{""type"":""string"",""description"":""Shaded, Rendered, Ghosted, Wireframe, Arctic...""}}}",
                (doc, a) =>
                {
                    var view = FindView(doc, Str(a, "view"));
                    var vp = view.ActiveViewport;
                    ZoomView(doc, view, a);

                    var originalMode = vp.DisplayMode;
                    string modeName = Str(a, "display_mode");
                    if (modeName != null)
                    {
                        var mode = Rhino.Display.DisplayModeDescription.FindByName(modeName)
                            ?? throw new ArgumentException("Unknown display mode: " + modeName);
                        vp.DisplayMode = mode;
                    }
                    try
                    {
                        int w = Math.Clamp(Int(a, "width", 1024), 64, 2048);
                        int h = Math.Clamp(Int(a, "height", 768), 64, 2048);
                        view.Redraw();
                        using var bmp = view.CaptureToBitmap(new System.Drawing.Size(w, h))
                            ?? throw new InvalidOperationException("Viewport capture failed.");
                        using var ms = new MemoryStream();
                        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        return new JsonObject
                        {
                            ["content"] = new JsonArray(
                                new JsonObject
                                {
                                    ["type"] = "image",
                                    ["data"] = Convert.ToBase64String(ms.ToArray()),
                                    ["mimeType"] = "image/png"
                                },
                                new JsonObject
                                {
                                    ["type"] = "text",
                                    ["text"] = "View '" + vp.Name + "' (" + vp.DisplayMode.EnglishName + "), " + w + "x" + h
                                }),
                            ["isError"] = false
                        };
                    }
                    finally
                    {
                        if (modeName != null) { vp.DisplayMode = originalMode; view.Redraw(); }
                    }
                });

            Add("camera", true,
                "Get or set a viewport camera. With no location/target it just reports the camera.",
                @"{""type"":""object"",""properties"":{""view"":{""type"":""string""},""location"":" + PointSchema + @",""target"":" + PointSchema + @",""lens_mm"":{""type"":""number""}}}",
                (doc, a) =>
                {
                    var view = FindView(doc, Str(a, "view"));
                    var vp = view.ActiveViewport;
                    if (a.ContainsKey("location") || a.ContainsKey("target"))
                    {
                        var loc = a.ContainsKey("location") ? P(a, "location") : vp.CameraLocation;
                        var tgt = a.ContainsKey("target") ? P(a, "target") : vp.CameraTarget;
                        vp.SetCameraLocations(tgt, loc);
                    }
                    if (a.ContainsKey("lens_mm")) vp.Camera35mmLensLength = Num(a, "lens_mm");
                    view.Redraw();
                    return JsonResult(new JsonObject
                    {
                        ["view"] = vp.Name,
                        ["location"] = Pt(vp.CameraLocation),
                        ["target"] = Pt(vp.CameraTarget),
                        ["lens_mm"] = Round(vp.Camera35mmLensLength),
                        ["perspective"] = vp.IsPerspectiveProjection
                    });
                });

            Add("zoom_view", true,
                "Zoom a viewport to everything, or to specific objects.",
                @"{""type"":""object"",""properties"":{""view"":{""type"":""string""},""zoom_to_ids"":{""type"":""array"",""items"":{""type"":""string""}}}}",
                (doc, a) =>
                {
                    var view = FindView(doc, Str(a, "view"));
                    if (!a.ContainsKey("zoom_to_ids")) a["zoom_extents"] = true;
                    ZoomView(doc, view, a);
                    view.Redraw();
                    return JsonResult(new JsonObject { ["view"] = view.ActiveViewport.Name });
                });
        }

        private static Rhino.Display.RhinoView FindView(RhinoDoc doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return doc.Views.ActiveView ?? doc.Views.First();
            return doc.Views.FirstOrDefault(v => string.Equals(v.ActiveViewport.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("No view named " + name);
        }

        private static void ZoomView(RhinoDoc doc, Rhino.Display.RhinoView view, JsonObject a)
        {
            var vp = view.ActiveViewport;
            if (a.ContainsKey("zoom_to_ids"))
            {
                var box = BoundingBox.Empty;
                foreach (var id in Ids(a, "zoom_to_ids"))
                    box.Union(Find(doc, id).Geometry.GetBoundingBox(true));
                if (box.IsValid) vp.ZoomBoundingBox(box);
            }
            else if (Bool(a, "zoom_extents", false))
            {
                vp.ZoomExtents();
            }
        }

        // ------------------------------------------------------------------ helpers

        private static JsonObject Summary(RhinoDoc doc, RhinoObject obj)
        {
            var bb = obj.Geometry.GetBoundingBox(true);
            return new JsonObject
            {
                ["id"] = obj.Id.ToString(),
                ["name"] = obj.Name ?? "",
                ["type"] = TypeName(obj),
                ["layer"] = LayerPath(doc, obj),
                ["bbox_min"] = Pt(bb.Min),
                ["bbox_max"] = Pt(bb.Max)
            };
        }

        private static string TypeName(RhinoObject obj) => obj.Geometry switch
        {
            SubD _ => "SubD",
            Mesh _ => "Mesh",
            Extrusion _ => "Extrusion",
            Brep b => b.Faces.Count == 1 ? "Surface" : "Polysurface",
            Surface _ => "Surface",
            Curve _ => "Curve",
            Rhino.Geometry.Point _ => "Point",
            _ => obj.ObjectType.ToString()
        };

        private static string LayerPath(RhinoDoc doc, RhinoObject obj)
        {
            int i = obj.Attributes.LayerIndex;
            return i >= 0 && i < doc.Layers.Count ? doc.Layers[i].FullPath : "";
        }

        private static Brep ToBrep(GeometryBase g) => g switch
        {
            Brep b => b.DuplicateBrep(),
            Extrusion e => e.ToBrep(true),
            Surface s => s.ToBrep(),
            _ => null
        };

        private static RhinoObject Find(RhinoDoc doc, Guid id) =>
            doc.Objects.FindId(id) ?? throw new ArgumentException("No object with id " + id);

        private static List<Guid> NewObjects(RhinoDoc doc, uint fromSerial) =>
            doc.Objects.Where(o => !o.IsDeleted && o.RuntimeSerialNumber >= fromSerial).Select(o => o.Id).ToList();

        private static JsonObject Added(RhinoDoc doc, JsonObject a, Guid id)
        {
            if (id == Guid.Empty) throw new InvalidOperationException("Rhino could not add the geometry (invalid input?).");
            return JsonResult(new JsonObject { ["created"] = GuidArray(new[] { id }) });
        }

        private static ObjectAttributes Attr(RhinoDoc doc, JsonObject a)
        {
            var attr = doc.CreateDefaultAttributes();
            ApplyAttr(doc, a, attr);
            return attr;
        }

        private static void ApplyAttr(RhinoDoc doc, JsonObject a, ObjectAttributes attr)
        {
            if (Str(a, "name") is string name) attr.Name = name;
            if (Str(a, "layer") is string layer) attr.LayerIndex = EnsureLayer(doc, layer);
            if (Str(a, "color") is string hex)
            {
                attr.ObjectColor = ParseColor(hex);
                attr.ColorSource = ObjectColorSource.ColorFromObject;
            }
        }

        private static int EnsureLayer(RhinoDoc doc, string fullPath)
        {
            int existing = doc.Layers.FindByFullPath(fullPath, -1);
            if (existing >= 0) return existing;

            Guid parent = Guid.Empty;
            int index = -1;
            string path = "";
            foreach (string part in fullPath.Split(new[] { "::" }, StringSplitOptions.RemoveEmptyEntries))
            {
                path = path.Length == 0 ? part : path + "::" + part;
                index = doc.Layers.FindByFullPath(path, -1);
                if (index < 0)
                {
                    var layer = new Layer { Name = part, ParentLayerId = parent };
                    index = doc.Layers.Add(layer);
                    if (index < 0) throw new InvalidOperationException("Could not create layer " + path);
                }
                parent = doc.Layers[index].Id;
            }
            return index;
        }

        private static System.Drawing.Color ParseColor(string hex)
        {
            hex = hex.Trim().TrimStart('#');
            if (hex.Length != 6) throw new ArgumentException("Color must be #RRGGBB");
            int v = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return System.Drawing.Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255);
        }

        private static string Hex(System.Drawing.Color c) => "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");

        private static double Round(double v) => Math.Round(v, 6);

        private static JsonArray Pt(Point3d p) => new JsonArray(Round(p.X), Round(p.Y), Round(p.Z));

        private static JsonArray GuidArray(IEnumerable<Guid> ids) =>
            new JsonArray(ids.Select(i => (JsonNode)i.ToString()).ToArray());

        private static string Clip(string s, int max = 20000) =>
            s == null ? "" : s.Length <= max ? s : s.Substring(0, max) + "\n...[truncated]";

        // argument readers
        private static string Str(JsonObject a, string key) =>
            a[key] is JsonValue v && v.TryGetValue(out string s) && !string.IsNullOrWhiteSpace(s) ? s : null;

        private static double Num(JsonObject a, string key) =>
            a[key] is JsonValue v ? v.GetValue<double>() : throw new ArgumentException("Missing number: " + key);

        private static int Int(JsonObject a, string key, int fallback) =>
            a[key] is JsonValue v ? (int)Math.Round(v.GetValue<double>()) : fallback;

        private static bool Bool(JsonObject a, string key, bool fallback) =>
            a[key] is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;

        private static Point3d ToPoint(JsonNode node, string key)
        {
            if (node is JsonArray arr && arr.Count >= 2)
                return new Point3d(arr[0].GetValue<double>(), arr[1].GetValue<double>(),
                    arr.Count > 2 ? arr[2].GetValue<double>() : 0);
            throw new ArgumentException(key + " must be [x,y,z]");
        }

        private static Point3d P(JsonObject a, string key) => ToPoint(a[key], key);
        private static Vector3d V(JsonObject a, string key) => new Vector3d(P(a, key));

        private static List<Point3d> Points(JsonObject a, string key)
        {
            var arr = a[key] as JsonArray ?? throw new ArgumentException(key + " must be a list of [x,y,z]");
            var pts = arr.Select(n => ToPoint(n, key)).ToList();
            if (pts.Count < 2) throw new ArgumentException("Need at least 2 points.");
            return pts;
        }

        private static List<Guid> Ids(JsonObject a, string key)
        {
            var arr = a[key] as JsonArray ?? throw new ArgumentException(key + " must be a list of object ids");
            return arr.Select(n => Guid.TryParse(n?.GetValue<string>(), out var g) ? g
                : throw new ArgumentException("Bad object id: " + n)).ToList();
        }

        private static JsonObject JsonResult(JsonObject payload, bool isError = false) => new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false })
            }),
            ["isError"] = isError
        };

        private static JsonObject ErrorResult(string message) => new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Error: " + message }),
            ["isError"] = true
        };
    }
}

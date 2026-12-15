using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Eto.Drawing;
using Eto.Forms;
using Rhino;
using Rhino.UI;

namespace RhinoAIStudioDock
{
    [System.Runtime.InteropServices.Guid("5B3AF836-97F2-4A9A-BB74-682B04C83983")]
    public sealed class RhinoAIStudioPanel : Panel, IPanel
    {
        public static Guid PanelId => typeof(RhinoAIStudioPanel).GUID;
        public string Title { get; } = "MAI-X";

        private sealed class ImageAttachment
        {
            public string OriginalPath { get; init; } = "";
            public string SafePath { get; init; } = "";
            public string PreviewPath { get; init; } = "";
            public string DisplayName { get; init; } = "";
        }

        private readonly WebView _web = new WebView();
        private readonly List<(string role, string name, string text)> _messages = new();
        private readonly List<ImageAttachment> _attachments = new();

        private readonly UITimer _selectionTimer = new UITimer { Interval = 0.8 };
        private string _lastSelectionHtml = "";
        private string _lockedSelectionHtml = "";
        private string _editMode = "auto";
        private bool _selectionUpdatePending;
        // A turn uses a fixed, document-owned MCP listener, never the shared router.
        private uint _targetDocSerial;
        private int _targetPort;
        private string _targetDocName = "";
        private bool _busy;
        private bool _mcpStarted;
        private bool _processingAttachments;
        private bool _connecting;
        private string _provider = "copilot";
        private string _modelingMode = "pro";
        private string _workflowMode = "model";
        private string _draft = "";
        private string _workingStage = "";

        private const int MaxAttachments = 4;
        private const long MaxAttachmentBytes = 12L * 1024L * 1024L;
        private const int MaxSafeImageDimension = 1600;
        private const int PreviewMaxWidth = 240;
        private const int PreviewMaxHeight = 180;

        public RhinoAIStudioPanel()
        {
            _messages.Add((
                "assistant",
                "MAI-X",
                "Ready. Choose an AI, attach a reference image if needed, then tell me what to create or modify."
            ));

            _web.DocumentLoading += OnDocumentLoading;
            Content = _web;
            _selectionTimer.Elapsed += async (sender, args) => await RefreshSelectionAsync();
            _selectionTimer.Start();
            Render();
            Eto.Forms.Application.Instance.AsyncInvoke(() => StartMcp(false));
        }

        private void OnDocumentLoading(object sender, WebViewLoadingEventArgs e)
        {
            if (e.Uri == null ||
                !string.Equals(e.Uri.Scheme, "rhinoai", StringComparison.OrdinalIgnoreCase))
                return;

            e.Cancel = true;

            string action = e.Uri.Host?.ToLowerInvariant() ?? "";
            var query = ParseQuery(e.Uri.Query);

            Eto.Forms.Application.Instance.AsyncInvoke(() =>
            {
                if (query.TryGetValue("draft", out var draft) && !_busy) _draft = draft;
                if (action == "workflow")
                {
                    if (!_busy && query.TryGetValue("value", out var workflow) && IsWorkflow(workflow))
                        _workflowMode = workflow;
                    Render();
                }
                else if (action == "send")
                {
                    string message = query.TryGetValue("message", out var m) ? m.Trim() : "";

                    if (!string.IsNullOrWhiteSpace(message) && !_busy)
                    {
                        string mode = query.TryGetValue("edit", out var edit) ? edit : "auto";
                        _editMode = mode == "modify" || mode == "detail" || mode == "replace" ? mode : "auto";
                        if (query.TryGetValue("workflow", out var requestedWorkflow) && IsWorkflow(requestedWorkflow))
                            _workflowMode = requestedWorkflow;
                        _draft = message;
                        SendMessage(message);
                    }
                }
                else if (action == "editmode")
                {
                    if (!_busy && query.TryGetValue("value", out var mode))
                        _editMode = mode == "modify" || mode == "detail" || mode == "replace" ? mode : "auto";
                }
                else if (action == "provider")
                {
                    string value = query.TryGetValue("value", out var v) ? v : "copilot";

                    if (!_busy && (value == "copilot" || value == "codex" || value == "claude"))
                        _provider = value;

                    Render();
                }
                else if (action == "mode")
                {
                    string value = query.TryGetValue("value", out var v) ? v : "pro";

                    if (!_busy && (value == "fast" || value == "pro"))
                        _modelingMode = value;

                    Render();
                }
                else if (action == "attach")
                {
                    AttachImages();
                }
                else if (action == "removeattachment")
                {
                    if (query.TryGetValue("index", out var raw) &&
                        int.TryParse(raw, out int index) &&
                        index >= 0 &&
                        index < _attachments.Count)
                    {
                        var removed = _attachments[index];
                        _attachments.RemoveAt(index);
                        CleanupAttachment(removed);
                    }

                    Render();
                }
                else if (action == "clearattachments")
                {
                    foreach (var attachment in _attachments)
                        CleanupAttachment(attachment);

                    _attachments.Clear();
                    Render();
                }
                else if (action == "connect")
                {
                    ConnectProvider(_provider);
                }
                else if (action == "mcp")
                {
                    StartMcp(true);
                    Render();
                }
                else if (action == "clear")
                {
                    if (_busy) return;
                    _messages.Clear();
                    _draft = "";

                    foreach (var attachment in _attachments)
                        CleanupAttachment(attachment);

                    _attachments.Clear();
                    _messages.Add(("assistant", "MAI-X", "New conversation started."));
                    Render();
                }
            });
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(query))
                return result;

            foreach (string part in query.TrimStart('?').Split('&'))
            {
                if (string.IsNullOrWhiteSpace(part))
                    continue;

                string[] kv = part.Split(new[] { '=' }, 2);

                string key = WebUtility.UrlDecode(kv[0] ?? "");
                string value = kv.Length > 1 ? WebUtility.UrlDecode(kv[1] ?? "") : "";

                result[key] = value;
            }

            return result;
        }

        // MAI-X runs its own Rhino MCP server, pinned to one document.
        private static int GetDocumentPort(RhinoDoc doc) => Mcp.MaixMcpServer.PortFor(doc);

        private static bool MultipleRhinoProcesses()
        {
            var processes = Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName);
            try { return processes.Length > 1; }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        private void VerifyTargetDocument()
        {
            string error = null;
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                try
                {
                    var doc = RhinoDoc.ActiveDoc;
                    if (doc == null || doc.RuntimeSerialNumber != _targetDocSerial ||
                        GetDocumentPort(doc) != _targetPort || _targetPort <= 0)
                        error = "Target document or MCP listener changed. Request stopped. Reopen the intended file and send again.";
                }
                catch (Exception ex) { error = "Cannot verify target document: " + ex.Message; }
            }));
            if (error != null) throw new InvalidOperationException(error);
        }

        private void StartMcp(bool addMessage)
        {
            try
            {
                if (_busy) return;
                var doc = RhinoDoc.ActiveDoc;
                if (doc == null)
                    throw new InvalidOperationException("No active Rhino document.");
                uint serial = doc.RuntimeSerialNumber;
                if (GetDocumentPort(doc) <= 0)
                    Mcp.MaixMcpServer.StartFor(doc);
                var current = RhinoDoc.ActiveDoc;
                int port = current != null && current.RuntimeSerialNumber == serial
                    ? GetDocumentPort(current) : 0;
                bool ok = _mcpStarted = port > 0;

                if (addMessage)
                {
                    _messages.Add((
                        "assistant",
                        "MAI-X",
                        ok ? "MAI-X launched and connected to this model." : "MAI-X could not launch for this model."
                    ));
                }
            }
            catch (Exception ex)
            {
                _mcpStarted = false;

                if (addMessage)
                    _messages.Add(("assistant", "MAI-X", "MCP error: " + ex.Message));
            }
        }

        private void AttachImages()
        {
            try
            {
                if (_processingAttachments)
                    return;

                if (_attachments.Count >= MaxAttachments)
                {
                    _messages.Add((
                        "assistant",
                        "MAI-X",
                        $"You can attach up to {MaxAttachments} images per message."
                    ));
                    Render();
                    return;
                }

                var dialog = new Eto.Forms.OpenFileDialog
                {
                    MultiSelect = true,
                    Title = "Attach reference image"
                };

                dialog.Filters.Add(new FileFilter(
                    "Images",
                    ".png",
                    ".jpg",
                    ".jpeg",
                    ".webp",
                    ".gif"
                ));

                DialogResult result = dialog.ShowDialog(RhinoEtoApp.MainWindow);

                if (result != DialogResult.Ok)
                    return;

                int availableSlots = MaxAttachments - _attachments.Count;

                var selectedFiles = dialog.Filenames
                    .Where(File.Exists)
                    .Where(file => !_attachments.Any(a =>
                        string.Equals(
                            a.OriginalPath,
                            file,
                            StringComparison.OrdinalIgnoreCase)))
                    .Take(availableSlots)
                    .ToList();

                if (selectedFiles.Count == 0)
                    return;

                _processingAttachments = true;
                Render();

                Task.Run(() =>
                {
                    var processed = new List<ImageAttachment>();
                    var errors = new List<string>();

                    foreach (string file in selectedFiles)
                    {
                        try
                        {
                            var info = new FileInfo(file);

                            if (info.Length > MaxAttachmentBytes)
                            {
                                errors.Add(
                                    $"{Path.GetFileName(file)} is too large. Keep each image under 12 MB."
                                );
                                continue;
                            }

                            processed.Add(ProcessImageAttachment(file));
                        }
                        catch (Exception ex)
                        {
                            errors.Add(
                                $"{Path.GetFileName(file)} could not be processed: {ex.Message}"
                            );
                        }
                    }

                    return Tuple.Create(processed, errors);
                })
                .ContinueWith(task =>
                {
                    Eto.Forms.Application.Instance.AsyncInvoke(() =>
                    {
                        _processingAttachments = false;

                        if (task.IsFaulted)
                        {
                            _messages.Add((
                                "assistant",
                                "MAI-X",
                                "Attachment processing failed."
                            ));
                            Render();
                            return;
                        }

                        foreach (var attachment in task.Result.Item1)
                        {
                            if (_attachments.Count >= MaxAttachments)
                            {
                                CleanupAttachment(attachment);
                                break;
                            }

                            _attachments.Add(attachment);
                        }

                        foreach (string error in task.Result.Item2)
                        {
                            _messages.Add((
                                "assistant",
                                "MAI-X",
                                error
                            ));
                        }

                        Render();
                    });
                });
            }
            catch (Exception ex)
            {
                _processingAttachments = false;
                _messages.Add(("assistant", "MAI-X", "Attachment error: " + ex.Message));
                Render();
            }
        }

        private static ImageAttachment ProcessImageAttachment(string originalPath)
        {
            string tempFolder = Path.Combine(
                Path.GetTempPath(),
                "RhinoAIStudio",
                "attachments"
            );

            Directory.CreateDirectory(tempFolder);

            string token = Guid.NewGuid().ToString("N");
            string safePath = Path.Combine(tempFolder, token + "_safe.png");
            string previewPath = Path.Combine(tempFolder, token + "_preview.png");

            using var source = new Bitmap(originalPath);

            Size safeSize = FitSize(
                source.Width,
                source.Height,
                MaxSafeImageDimension,
                MaxSafeImageDimension
            );

            using (var safeBitmap = new Bitmap(
                safeSize.Width,
                safeSize.Height,
                PixelFormat.Format32bppRgba))
            {
                using (var graphics = new Graphics(safeBitmap))
                {
                    graphics.Clear(Colors.White);
                    graphics.DrawImage(
                        source,
                        new RectangleF(0, 0, safeSize.Width, safeSize.Height)
                    );
                }

                safeBitmap.Save(safePath, ImageFormat.Png);

                Size previewSize = FitSize(
                    safeSize.Width,
                    safeSize.Height,
                    PreviewMaxWidth,
                    PreviewMaxHeight
                );

                using var previewBitmap = new Bitmap(
                    previewSize.Width,
                    previewSize.Height,
                    PixelFormat.Format32bppRgba
                );

                using (var graphics = new Graphics(previewBitmap))
                {
                    graphics.Clear(Colors.White);
                    graphics.DrawImage(
                        safeBitmap,
                        new RectangleF(0, 0, previewSize.Width, previewSize.Height)
                    );
                }

                previewBitmap.Save(previewPath, ImageFormat.Png);
            }

            return new ImageAttachment
            {
                OriginalPath = originalPath,
                SafePath = safePath,
                PreviewPath = previewPath,
                DisplayName = Path.GetFileName(originalPath)
            };
        }

        private static Size FitSize(
            int width,
            int height,
            int maxWidth,
            int maxHeight)
        {
            if (width <= 0 || height <= 0)
                return new Size(1, 1);

            double scale = Math.Min(
                1.0,
                Math.Min(
                    (double)maxWidth / width,
                    (double)maxHeight / height
                )
            );

            int newWidth = Math.Max(1, (int)Math.Round(width * scale));
            int newHeight = Math.Max(1, (int)Math.Round(height * scale));

            return new Size(newWidth, newHeight);
        }

        private static void CleanupAttachment(ImageAttachment attachment)
        {
            if (attachment == null)
                return;

            foreach (string path in new[] { attachment.SafePath, attachment.PreviewPath })
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        File.Delete(path);
                }
                catch
                {
                }
            }
        }

        private sealed class SelectionSnapshot
        {
            public string Html { get; init; } = "";
            public string Context { get; init; } = "";
            public int Count { get; init; }
            public bool HasSubObjects { get; init; }
        }

        private static string SelectionType(Rhino.DocObjects.RhinoObject obj)
        {
            var g = obj.Geometry;
            if (g is Rhino.Geometry.SubD) return "SubD";
            if (g is Rhino.Geometry.Mesh) return "Mesh";
            if (g is Rhino.Geometry.Extrusion) return "Extrusion";
            if (g is Rhino.Geometry.Brep b) return b.Faces.Count == 1 ? "Surface (Brep)" : "Polysurface (Brep)";
            if (g is Rhino.Geometry.Surface) return "Surface";
            if (g is Rhino.Geometry.Curve) return "Curve";
            return obj.ObjectType.ToString();
        }

        private static SelectionSnapshot CaptureSelection(bool details)
        {
            var doc = RhinoDoc.ActiveDoc;
            if (doc == null)
                return new SelectionSnapshot { Html = "<div class='selnone'>No active document</div>" };
            var objects = doc.Objects.GetSelectedObjects(false, true)
                .Where(o => o != null && o.IsSelected(true) != 0).OrderBy(o => o.Id).ToList();
            if (objects.Count == 0)
                return new SelectionSnapshot { Html = "<div class='selnone'>No geometry selected - whole-model request</div>" };
            var html = new StringBuilder();
            var context = new StringBuilder();
            bool hasSub = false;
            html.Append("<div class='selcount'>" + objects.Count + " object(s) selected</div>");
            if (details)
            {
                context.AppendLine("SELECTION SNAPSHOT AT SEND (fixed scope for every Pro pass):");
                context.AppendLine("Document: " + doc.Name + "; runtime serial: " + doc.RuntimeSerialNumber + "; units: " + doc.ModelUnitSystem + "; tolerance: " + doc.ModelAbsoluteTolerance.ToString("G", System.Globalization.CultureInfo.InvariantCulture));
            }
            for (int i = 0; i < objects.Count; i++)
            {
                var obj = objects[i];
                var g = obj.Geometry;
                string type = SelectionType(obj);
                string name = string.IsNullOrWhiteSpace(obj.Name) ? "Unnamed " + type : obj.Name;
                string layer = doc.Layers[obj.Attributes.LayerIndex]?.FullPath ?? "(unknown layer)";
                var indices = obj.GetSelectedSubObjects();
                string sub = indices == null || indices.Length == 0 ? "" :
                    string.Join(", ", indices.Select(c => c.ComponentIndexType + ":" + c.Index));
                if (obj.IsSelected(false) == 0 && string.IsNullOrEmpty(sub))
                    sub = "sub-object selection (index unavailable)";
                hasSub |= !string.IsNullOrEmpty(sub);
                if (i < 5)
                    html.Append("<div class='selitem'><b>" + Escape(name) + "</b><span>" +
                        Escape(type + " - " + layer + (string.IsNullOrEmpty(sub) ? "" : " - " + sub)) + "</span></div>");
                if (!details) continue;
                context.AppendLine("TARGET " + (i + 1) + ": GUID=" + obj.Id + "; name=" + name + "; type=" + type + "; layer=" + layer);
                if (!string.IsNullOrEmpty(sub))
                    context.AppendLine("Selected subcomponents only: " + sub + ". Never edit whole parent as fallback.");
                if (g == null) continue;
                var bb = g.GetBoundingBox(true);
                if (bb.IsValid)
                {
                    string F(double n) => n.ToString("G12", System.Globalization.CultureInfo.InvariantCulture);
                    string P(Rhino.Geometry.Point3d p) => F(p.X) + "," + F(p.Y) + "," + F(p.Z);
                    context.AppendLine("World bbox min=(" + P(bb.Min) + "), max=(" + P(bb.Max) + "); XYZ extents=(" +
                        F(bb.Max.X-bb.Min.X) + "," + F(bb.Max.Y-bb.Min.Y) + "," + F(bb.Max.Z-bb.Min.Z) + ")");
                }
                if (g is Rhino.Geometry.Brep brep)
                    context.AppendLine("Brep faces=" + brep.Faces.Count + "; edges=" + brep.Edges.Count + "; solid=" + brep.IsSolid);
                else if (g is Rhino.Geometry.Mesh mesh)
                    context.AppendLine("Mesh vertices=" + mesh.Vertices.Count + "; faces=" + mesh.Faces.Count + "; closed=" + mesh.IsClosed);
                else if (g is Rhino.Geometry.Extrusion extrusion)
                    context.AppendLine("Extrusion solid=" + extrusion.IsSolid);
            }
            if (objects.Count > 5) html.Append("<div class='selnone'>+" + (objects.Count - 5) + " more</div>");
            return new SelectionSnapshot { Html = html.ToString(), Context = context.ToString(), Count = objects.Count, HasSubObjects = hasSub };
        }

        private string BuildSelectionHtml()
        {
            if (_busy && !string.IsNullOrEmpty(_lockedSelectionHtml))
                return "<div class='selnone'>Selection locked for this request</div>" + _lockedSelectionHtml;
            try { return CaptureSelection(false).Html; }
            catch { return "<div class='selnone'>Selection unavailable - reselect before sending</div>"; }
        }

        private async Task RefreshSelectionAsync()
        {
            if (_busy || _selectionUpdatePending) return;
            string html = BuildSelectionHtml();
            if (html == _lastSelectionHtml) return;
            _selectionUpdatePending = true;
            try
            {
                string encoded = System.Text.Json.JsonSerializer.Serialize(html);
                await _web.ExecuteScriptAsync("(function(){var n=document.getElementById('selectionInfo');if(n)n.innerHTML=" + encoded + ";})()");
                _lastSelectionHtml = html;
            }
            catch { _lastSelectionHtml = ""; }
            finally { _selectionUpdatePending = false; }
        }

        private static string ScopeRequest(string message, SelectionSnapshot selection, string mode)
        {
            if (selection.Count == 0) return message;
            var sb = new StringBuilder();
            sb.AppendLine(message);
            sb.AppendLine();
            sb.AppendLine("TARGETED EDIT CONTEXT - the selection is the edit scope unless the user explicitly identifies an object as a read-only reference.");
            sb.AppendLine(selection.Context);
            sb.AppendLine("Editing mode: " + mode);
            sb.AppendLine("Look up these exact GUIDs using Rhino MCP in the active document. Check document identity, target existence, type and geometry before any edit. Never infer target identity from a name or the live selection alone.");
            sb.AppendLine("Preserve all unrelated existing objects, attributes, layers and transforms. Read other objects for context only. Do not use global select-all, delete, purge, transforms or document-wide edits.");
            sb.AppendLine("Only modify specified targets and new objects created for this request. If the user identifies a reference object, do not modify it. If target identity is ambiguous, document changed, or required tools are unavailable, stop and report the limitation.");
            sb.AppendLine("If a target must be replaced, validate replacement before deleting it; record old GUID to new GUID mapping. All subsequent passes must follow the mapping and build report rather than current selection.");
            sb.AppendLine("If a subcomponent is selected, limit edits to that subcomponent; if unsupported, stop rather than edit the whole parent.");
            sb.AppendLine("Preserve target placement and unrequested boundaries, form and interfaces. Use attached images or designated reference geometry for detail, compare against the selected geometry rather than building a new unrelated model.");
            if (mode == "detail")
                sb.AppendLine("ADD DETAIL: preserve original target geometry; create coordinated secondary geometry only. Do not replace or delete target.");
            else if (mode == "replace")
                sb.AppendLine("REPLACE: rebuild only selected targets as requested, validate replacements, retain placement and relevant attributes, then remove only superseded targets.");
            else if (mode == "modify")
                sb.AppendLine("MODIFY: edit selected targets in place where possible; preserve identity and unrequested features. Avoid replacement unless necessary.");
            else
                sb.AppendLine("AUTO: choose modify, add detail or replace based on the explicit request, preferring least destructive approach.");
            sb.AppendLine("During inspection and repair, report target GUIDs, new GUIDs, replacements, changes actually made and failed checks. Do not claim successful editing without inspection.");
            return sb.ToString();
        }

        private async void SendMessage(string message)
        {
            if (_processingAttachments)
                return;

            // Resolve before consuming images or sending anything to AI.
            try
            {
                var doc = RhinoDoc.ActiveDoc;
                if (doc == null) throw new InvalidOperationException("No active Rhino document.");
                uint serial = doc.RuntimeSerialNumber;
                if (_provider == "copilot" || _provider == "codex" || _provider == "claude")
                {
                    if (GetDocumentPort(doc) <= 0) StartMcp(false);
                    doc = RhinoDoc.ActiveDoc;
                    if (doc == null || doc.RuntimeSerialNumber != serial)
                        throw new InvalidOperationException("The active file changed while connecting MCP.");
                    int port = GetDocumentPort(doc);
                    if (port <= 0)
                        throw new InvalidOperationException("MAI-X could not launch for this model. Click Launch MAI-X, then retry. No modelling was sent.");
                    _targetPort = port;
                    _mcpStarted = true;
                }
                else
                {
                    if (MultipleRhinoProcesses())
                        throw new InvalidOperationException("Multi-window document lock is currently supported for Copilot and Codex. Choose one of these or close the other Rhino windows.");
                    _targetPort = 0;
                    if (!_mcpStarted) StartMcp(false);
                }
                _targetDocSerial = serial;
                _targetDocName = string.IsNullOrWhiteSpace(doc.Name) ? "Untitled" : doc.Name;
            }
            catch (Exception ex)
            {
                _messages.Add(("assistant", "MAI-X", "Document lock: " + ex.Message));
                Render();
                return;
            }

            SelectionSnapshot selection;
            try { selection = CaptureSelection(true); }
            catch (Exception ex)
            {
                _messages.Add(("assistant", "MAI-X", "Cannot read the Rhino selection. Reselect and retry: " + ex.Message));
                Render();
                return;
            }
            if (selection.Count > 50 || (selection.HasSubObjects && _editMode == "replace"))
            {
                _messages.Add(("assistant", "MAI-X", selection.Count > 50 ?
                    "Select 50 or fewer objects for a focused edit." :
                    "Replace mode requires whole objects. Select the whole object or use Modify/Add Detail."));
                Render();
                return;
            }
            if (_workflowMode == "image" && _attachments.Count == 0)
            {
                _messages.Add(("assistant", "MAI-X", "Attach a reference image first, then describe the geometry or dimensions you want."));
                Render();
                return;
            }
            string scopedMessage = ScopeRequest(message, selection, _editMode);
            scopedMessage = WorkflowInstructions(_workflowMode) + "\n\n" + scopedMessage;
            scopedMessage += "\n\nTARGET DOCUMENT: " + _targetDocName +
                "; Rhino process ID: " + Environment.ProcessId + "; document serial: " + _targetDocSerial +
                ". Work only in the originating file. Never open, close, switch or spawn documents or instances. " +
                ((_provider == "copilot" || _provider == "codex" || _provider == "claude") ? "Use only the session's direct rhino_locked MCP server. Never use any other Rhino server or router. If unavailable, stop." : "Do not use other Rhino instances.");
            _lockedSelectionHtml = selection.Html;
            _busy = true;
            _draft = "";

            var attachmentsForTurn = _attachments.ToList();
            _attachments.Clear();

            var safePathsForTurn = attachmentsForTurn
                .Select(a => a.SafePath)
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .ToList();

            string attachmentNote = attachmentsForTurn.Count > 0
                ? $"\n\n[{attachmentsForTurn.Count} reference image(s) attached]"
                : "";

            string selectionNote = selection.Count > 0 ? "\n[" + selection.Count + " selected target(s) - " + _editMode + "]" : "";
            _messages.Add(("user", "You", "[" + WorkflowLabel(_workflowMode) + "] " + message + selectionNote + attachmentNote));
            Render();

            string providerForTurn = _provider;
            _workingStage = UseProWorkflow()
                ? "Analysing..."
                : "Working...";
            Render();

            try
            {
                string response = await Task.Run(() =>
                    RunProvider(providerForTurn, scopedMessage, safePathsForTurn));

                Eto.Forms.Application.Instance.AsyncInvoke(() =>
                {
                    _messages.Add((
                        "assistant",
                        ProviderDisplayName(providerForTurn),
                        string.IsNullOrWhiteSpace(response) ? "Task completed." : response
                    ));

                    _busy = false;
                    _workingStage = "";
                    Render();
                });
            }
            catch (Exception ex)
            {
                Eto.Forms.Application.Instance.AsyncInvoke(() =>
                {
                    _messages.Add((
                        "assistant",
                        ProviderDisplayName(providerForTurn),
                        FriendlyError(providerForTurn, ex.Message)
                    ));

                    _busy = false;
                    _workingStage = "";
                    Render();
                });
            }
            finally
            {
                foreach (var attachment in attachmentsForTurn)
                    CleanupAttachment(attachment);
            }
        }

        private static string FriendlyError(string provider, string message)
        {
            string m = message ?? "";
            if (m.IndexOf("not logged in", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.IndexOf("/login", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.IndexOf("please log in", StringComparison.OrdinalIgnoreCase) >= 0 ||
                m.IndexOf("not authenticated", StringComparison.OrdinalIgnoreCase) >= 0)
                return ProviderDisplayName(provider) + " is not signed in yet. Click Sign in, finish signing in " +
                    "in the browser (type /login in the window if asked), close the window, then send again.";
            return "AI error: " + m;
        }

        private static bool IsWorkflow(string value) =>
            value == "model" || value == "organize" || value == "edit" || value == "analyze" || value == "image";

        private static string WorkflowLabel(string value) => value switch
        {
            "organize" => "Organize", "edit" => "Edit", "analyze" => "Analyze", "image" => "Image", _ => "Model"
        };

        private bool UseProWorkflow() => _modelingMode == "pro" &&
            (_workflowMode == "model" || _workflowMode == "edit" || _workflowMode == "image");

        private static string WorkflowInstructions(string mode) => mode switch
        {
            "organize" => "WORKFLOW: ORGANIZE. Manage layers, groups, object names and materials only as requested. Inspect first. Preserve geometry, positions and unrelated attributes. Report duplicates without deleting them unless explicitly requested. Do not purge or reorganize unrelated objects.",
            "edit" => "WORKFLOW: EDIT. Identify exact selected or explicitly named objects before editing. Prefer non-destructive targeted modifications. Preserve unrelated geometry, location, topology and attributes. If no target can be identified, ask the user to select it. Inspect the result and report the actual changes.",
            "analyze" => "WORKFLOW: ANALYZE (READ-ONLY). Only inspect and report. Do not create, edit, delete, move, select, rename, repair, transform, change layers or otherwise mutate the document. Check relevant dimensions, tolerances, valid geometry, naked edges, overlaps and potential clashes with available read-only inspection tools. Report measured findings and limitations; propose fixes but never execute them. Do not claim checks not performed.",
            "image" => "WORKFLOW: IMAGE TO 3D. Examine attached images carefully, distinguish visible facts from inferred dimensions, reconstruct primary form before details, preserve the reference's proportions, build editable Rhino geometry, then compare and inspect. Do not merely describe the image when the user requests a model.",
            _ => "WORKFLOW: MODEL. Create requested geometry using appropriate Rhino curves, surfaces, Breps, solids or SubD. Plan dimensions and connections first. Preserve unrelated objects and verify geometry quality."
        };

        private string RunProvider(string provider, string userMessage, List<string> attachments)
        {
            if (provider == "copilot")
            {
                if (UseProWorkflow())
                    return RunProWorkflow(userMessage, attachments, (prompt, images) => ExecuteCopilot(RequireExecutable("copilot"), prompt, images));

                return RunCopilot(userMessage, attachments);
            }

            if (provider == "codex")
            {
                string codex = RequireExecutable("codex");
                if (UseProWorkflow())
                    return RunProWorkflow(userMessage, attachments,
                        (prompt, images) => ExecuteCodex(codex, prompt, images));
                return ExecuteCodex(codex, BuildPrompt(userMessage, attachments), attachments);
            }

            if (provider == "claude")
            {
                string claude = RequireExecutable("claude");
                if (UseProWorkflow())
                    return RunProWorkflow(userMessage, attachments,
                        (prompt, images) => ExecuteClaude(claude, prompt, images));
                return ExecuteClaude(claude, BuildPrompt(userMessage, attachments), attachments);
            }

            throw new Exception("Unknown AI provider.");
        }

        private string BuildPrompt(string userMessage, List<string> attachments)
        {
            var sb = new StringBuilder();

            sb.AppendLine("You are MAI-X, connected directly to Rhino 8.");
            sb.AppendLine();
            sb.AppendLine("Rhino is already running and an active document is open.");
            sb.AppendLine("Use only the rhino_locked Rhino MCP server.");
            sb.AppendLine();
            sb.AppendLine("For modelling, editing, inspection, layers, transforms, Grasshopper,");
            sb.AppendLine("view capture, geometry analysis, selections, or other Rhino operations:");
            sb.AppendLine();
            sb.AppendLine("USE THE RHINO MCP TOOLS DIRECTLY.");
            sb.AppendLine();
            sb.AppendLine("Do not launch another Rhino application.");
            sb.AppendLine("Work in the CURRENT ACTIVE RHINO DOCUMENT.");
            sb.AppendLine("Do not tell the user to manually model something when Rhino MCP can do it.");
            sb.AppendLine("Preserve existing geometry unless the user asks to change it.");
            sb.AppendLine("If a reference image is attached, inspect it and use it as visual guidance.");
            sb.AppendLine();

            if (UseProWorkflow())
            {
                sb.AppendLine("PRO MODELING MODE IS ON.");
                sb.AppendLine("Do not jump directly to a few primitive boxes and stop.");
                sb.AppendLine("Think like an experienced Rhino architectural modeller.");
                sb.AppendLine();
                sb.AppendLine("WORKFLOW:");
                sb.AppendLine("1. ANALYSE FIRST: understand the reference/request, identify the primary massing, structure, slabs, walls, roof/canopy, openings, frames, secondary details and repeated elements.");
                sb.AppendLine("2. PLAN: establish a consistent origin, main axes, levels, proportions and key dimensions before creating detailed geometry.");
                sb.AppendLine("3. PRIMARY GEOMETRY: create clean construction curves/surfaces/solids for the major components first. Prefer editable, intentional geometry over many disconnected primitives.");
                sb.AppendLine("4. CONNECTIONS: make intersections intentional. Align faces and endpoints, trim/split/join correctly, and use BooleanUnion/BooleanDifference/BooleanIntersection when appropriate.");
                sb.AppendLine("5. CLEANLINESS: avoid duplicate geometry, accidental overlaps, floating parts, tiny sliver surfaces, unnecessary coplanar faces and disconnected pieces.");
                sb.AppendLine("6. DETAIL PASS: after the main form is correct, add openings, recesses, frames, parapets, roof edges, facade depth, supports and visible secondary details from the request/reference.");
                sb.AppendLine("7. GEOMETRY QA: inspect the result using Rhino MCP before finishing. Check object locations, bounding boxes, intersections, valid Breps/solids, joins, naked/non-manifold edges where relevant, and whether related architectural parts actually meet.");
                sb.AppendLine("8. FIX PASS: if the QA finds gaps, bad joins, invalid geometry, collisions, floating elements or poor connections, correct them before reporting completion.");
                sb.AppendLine("9. VISUAL REVIEW: inspect the model/view again and make a final refinement pass so the overall silhouette, proportions and important details match the reference/request as closely as the available information allows.");
                sb.AppendLine();
                sb.AppendLine("Do not stop at rough massing unless the user explicitly asks only for massing.");
                sb.AppendLine("Use fewer, cleaner, better-connected objects rather than many crude primitives.");
                sb.AppendLine("If dimensions are not provided, infer sensible proportions from the reference and keep them internally consistent.");
            }
            else
            {
                sb.AppendLine(_workflowMode == "analyze" ? "Inspection only: no document modifications or repair pass." : _workflowMode == "organize" ? "Organization only: keep existing geometry unchanged." : "Fast modeling: prioritize speed while keeping geometry valid and connected.");
            }

            sb.AppendLine();
            sb.AppendLine(_workflowMode == "analyze" ? "Report inspection findings only. Do not modify geometry." : "After finishing, briefly explain what you created or changed.");

            if (attachments.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("REFERENCE IMAGE FILES:");

                foreach (string image in attachments)
                    sb.AppendLine("- " + image);
            }

            sb.AppendLine();
            sb.AppendLine("USER REQUEST:");
            sb.AppendLine(userMessage);

            return sb.ToString();
        }

        private void SetWorkingStage(string stage)
        {
            _workingStage = stage ?? "";

            try
            {
                Eto.Forms.Application.Instance.AsyncInvoke(() =>
                {
                    if (_busy)
                        Render();
                });
            }
            catch
            {
            }
        }

        private string BuildProAnalysisPrompt(string userMessage, List<string> attachments)
        {
            var sb = new StringBuilder();

            sb.AppendLine("You are the ANALYSIS PLANNER for MAI-X.");
            sb.AppendLine("This is PASS 1 of 4: ANALYSE ONLY.");
            sb.AppendLine();
            sb.AppendLine("Do NOT create, delete, move, transform, trim, join or modify Rhino geometry in this pass.");
            sb.AppendLine("Your only job is to produce a precise modelling plan for the next pass.");
            sb.AppendLine();
            sb.AppendLine("Analyse the user's request and any attached reference image(s).");
            sb.AppendLine("If useful, you may inspect the CURRENT Rhino document using read-only Rhino MCP inspection tools, but do not modify it.");
            sb.AppendLine();
            sb.AppendLine("Return a structured plan containing:");
            sb.AppendLine("- overall form and architectural intent");
            sb.AppendLine("- inferred coordinate system/origin and principal axes");
            sb.AppendLine("- key levels, proportions and dimensions, clearly marking inferred values");
            sb.AppendLine("- component hierarchy: massing, slabs, walls, columns/supports, roof/canopy, openings, frames, facade elements and secondary details");
            sb.AppendLine("- recommended Rhino construction method for each component");
            sb.AppendLine("- where components must physically meet, intersect, trim, join or boolean");
            sb.AppendLine("- repeated elements/patterns that should be generated consistently");
            sb.AppendLine("- likely geometry risks: gaps, overlaps, slivers, floating pieces, invalid solids or poor joins");
            sb.AppendLine("- an ordered modelling sequence");
            sb.AppendLine();
            sb.AppendLine("Be concrete and implementation-focused. Do not give generic design advice.");

            if (attachments.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("REFERENCE IMAGE FILES:");
                foreach (string image in attachments)
                    sb.AppendLine("- " + image);
            }

            sb.AppendLine();
            sb.AppendLine("USER REQUEST:");
            sb.AppendLine(userMessage);

            return sb.ToString();
        }

        private string BuildProBuildPrompt(
            string userMessage,
            List<string> attachments,
            string plan)
        {
            var sb = new StringBuilder();

            sb.AppendLine("You are the BUILD MODELLER for MAI-X.");
            sb.AppendLine("This is PASS 2 of 4: BUILD.");
            sb.AppendLine();
            sb.AppendLine("USE RHINO MCP TOOLS DIRECTLY and work in the CURRENT ACTIVE RHINO DOCUMENT.");
            sb.AppendLine("Do not launch another Rhino instance.");
            sb.AppendLine();
            sb.AppendLine("Execute the modelling plan below. Do not merely describe what should be modelled.");
            sb.AppendLine("Build the model in a disciplined order: primary construction geometry, main solids/surfaces, connections, openings, then visible secondary details.");
            sb.AppendLine();
            sb.AppendLine("QUALITY RULES:");
            sb.AppendLine("- Prefer clean curves, surfaces and Breps over piles of unrelated primitive boxes.");
            sb.AppendLine("- Use consistent axes, levels, proportions and inferred dimensions from the plan.");
            sb.AppendLine("- Make connected architectural parts actually meet.");
            sb.AppendLine("- Use trim/split/join and BooleanUnion/BooleanDifference/BooleanIntersection where appropriate.");
            sb.AppendLine("- Avoid duplicates, accidental overlaps, tiny sliver faces, floating pieces and unnecessary coplanar fragments.");
            sb.AppendLine("- Preserve unrelated existing geometry.");
            sb.AppendLine("- Do not stop at rough massing unless the user explicitly requested only massing.");
            sb.AppendLine("- Add the visible architectural depth and secondary elements that materially define the reference.");
            sb.AppendLine();
            sb.AppendLine("MODELLING PLAN:");
            sb.AppendLine(plan);

            if (attachments.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("REFERENCE IMAGE FILES:");
                foreach (string image in attachments)
                    sb.AppendLine("- " + image);
            }

            sb.AppendLine();
            sb.AppendLine("ORIGINAL USER REQUEST:");
            sb.AppendLine(userMessage);
            sb.AppendLine();
            sb.AppendLine("When this pass is complete, give a short factual summary of what you actually created.");

            return sb.ToString();
        }

        private string BuildProInspectPrompt(
            string userMessage,
            List<string> attachments,
            string plan,
            string buildResult)
        {
            var sb = new StringBuilder();

            sb.AppendLine("You are the GEOMETRY QA INSPECTOR for MAI-X.");
            sb.AppendLine("This is PASS 3 of 4: INSPECT ONLY.");
            sb.AppendLine();
            sb.AppendLine("Do NOT modify Rhino geometry in this pass.");
            sb.AppendLine("Inspect the CURRENT ACTIVE RHINO DOCUMENT using Rhino MCP.");
            sb.AppendLine("Use object inspection, geometry analysis, bounding boxes, intersections and viewport/view capture tools where useful.");
            sb.AppendLine();
            sb.AppendLine("Check specifically for:");
            sb.AppendLine("- disconnected elements that should meet");
            sb.AppendLine("- gaps at roof/wall/slab/frame/support connections");
            sb.AppendLine("- unintended overlaps or collisions");
            sb.AppendLine("- duplicate objects");
            sb.AppendLine("- invalid Breps or failed solids");
            sb.AppendLine("- naked/non-manifold edges where closed solids are expected");
            sb.AppendLine("- floating or misplaced pieces");
            sb.AppendLine("- inconsistent levels, axes or proportions");
            sb.AppendLine("- missing major details visible in the reference");
            sb.AppendLine("- crude geometry that can be replaced by cleaner joined/trimmed/booleaned geometry");
            sb.AppendLine();
            sb.AppendLine("Compare the result against the original request and reference image(s).");
            sb.AppendLine("Return a concise, prioritised FIX LIST with exact objects/areas/issues to repair.");
            sb.AppendLine("If an item is already correct, do not invent a problem.");
            sb.AppendLine();
            sb.AppendLine("ORIGINAL PLAN:");
            sb.AppendLine(plan);
            sb.AppendLine();
            sb.AppendLine("BUILD PASS REPORT:");
            sb.AppendLine(buildResult);

            if (attachments.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("REFERENCE IMAGE FILES:");
                foreach (string image in attachments)
                    sb.AppendLine("- " + image);
            }

            sb.AppendLine();
            sb.AppendLine("ORIGINAL USER REQUEST:");
            sb.AppendLine(userMessage);

            return sb.ToString();
        }

        private string BuildProRepairPrompt(
            string userMessage,
            List<string> attachments,
            string plan,
            string qaReport)
        {
            var sb = new StringBuilder();

            sb.AppendLine("You are the SENIOR RHINO REPAIR MODELLER for MAI-X.");
            sb.AppendLine("This is PASS 4 of 4: REPAIR AND REFINE.");
            sb.AppendLine();
            sb.AppendLine("USE RHINO MCP TOOLS DIRECTLY in the CURRENT ACTIVE RHINO DOCUMENT.");
            sb.AppendLine("Fix the QA issues below. Do not just explain them.");
            sb.AppendLine();
            sb.AppendLine("REPAIR PRIORITY:");
            sb.AppendLine("1. invalid or broken geometry");
            sb.AppendLine("2. disconnected architectural connections");
            sb.AppendLine("3. wrong overlaps/collisions and bad booleans");
            sb.AppendLine("4. major proportion/alignment errors");
            sb.AppendLine("5. missing important architectural details");
            sb.AppendLine("6. cleanup of duplicates, slivers and unnecessary primitive fragments");
            sb.AppendLine();
            sb.AppendLine("After repairs, inspect the corrected areas again before finishing.");
            sb.AppendLine("Do not delete correct geometry just to rebuild it differently.");
            sb.AppendLine("Keep the result clean, editable and as faithful to the request/reference as possible.");
            sb.AppendLine();
            sb.AppendLine("QA FIX LIST:");
            sb.AppendLine(qaReport);
            sb.AppendLine();
            sb.AppendLine("ORIGINAL PLAN:");
            sb.AppendLine(plan);

            if (attachments.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("REFERENCE IMAGE FILES:");
                foreach (string image in attachments)
                    sb.AppendLine("- " + image);
            }

            sb.AppendLine();
            sb.AppendLine("ORIGINAL USER REQUEST:");
            sb.AppendLine(userMessage);
            sb.AppendLine();
            sb.AppendLine("Finish with a short summary of the final model and the repairs you made.");

            return sb.ToString();
        }

        private string RunProWorkflow(string userMessage, List<string> attachments,
            Func<string, List<string>, string> execute)
        {

            SetWorkingStage("Pass 1/4 · Analysing...");
            string plan = execute(
                BuildProAnalysisPrompt(userMessage, attachments),
                attachments
            );

            if (string.IsNullOrWhiteSpace(plan))
                throw new Exception("Pro Modeling analysis pass returned no plan.");

            SetWorkingStage("Pass 2/4 · Building...");
            string buildResult = execute(
                BuildProBuildPrompt(userMessage, attachments, plan),
                attachments
            );

            SetWorkingStage("Pass 3/4 · Inspecting...");
            string qaReport = execute(
                BuildProInspectPrompt(
                    userMessage,
                    attachments,
                    plan,
                    buildResult
                ),
                attachments
            );

            SetWorkingStage("Pass 4/4 · Repairing...");
            string finalResult = execute(
                BuildProRepairPrompt(
                    userMessage,
                    attachments,
                    plan,
                    qaReport
                ),
                attachments
            );

            SetWorkingStage("Finishing...");

            if (string.IsNullOrWhiteSpace(finalResult))
                finalResult = "Pro Modeling completed: analysed, built, inspected and repaired the Rhino model.";

            return finalResult;
        }

        private string ExecuteCopilot(
            string copilot,
            string prompt,
            List<string> attachments)
        {
            VerifyTargetDocument();
            string directConfig = System.Text.Json.JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["rhino_locked"] = new
                    {
                        type = "http",
                        url = "http://localhost:" + _targetPort + "/",
                        tools = new[] { "*" }
                    }
                }
            });
            var args = new List<string>
            {
                "--session-id", Guid.NewGuid().ToString(),
                "--additional-mcp-config=" + directConfig,
                "--disable-mcp-server=rhino",
                "--enable-mcp-server=rhino_locked",
                "--allow-tool=rhino_locked",
                "--no-ask-user",
                "--no-auto-update",
                "--stream=off",
                "--no-color"
            };

            foreach (string image in attachments)
                args.Add("--attachment=" + image);

            args.Add("-s");
            args.Add("-p");
            args.Add(prompt);

            var result = RunProcess(copilot, args);

            string combined = (result.output ?? "") + "\n" + (result.error ?? "");

            if (combined.Contains("SessionInUseError", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("is in use by another Copilot process", StringComparison.OrdinalIgnoreCase))
            {
                VerifyTargetDocument();
                args[1] = Guid.NewGuid().ToString();
                result = RunProcess(copilot, args);
            }

            if (result.exitCode != 0)
                throw new Exception(
                    string.IsNullOrWhiteSpace(result.error) ? result.output : result.error
                );

            return (result.output ?? "").Trim();
        }

        private string RunCopilot(string userMessage, List<string> attachments)
        {
            string copilot = FindExecutable("copilot");

            if (string.IsNullOrWhiteSpace(copilot))
                throw new Exception("GitHub Copilot CLI not found.");

            return ExecuteCopilot(
                copilot,
                BuildPrompt(userMessage, attachments),
                attachments
            );
        }

        private static string RequireExecutable(string name)
        {
            string executable = FindExecutable(name);
            if (string.IsNullOrWhiteSpace(executable))
                throw new InvalidOperationException(name == "codex"
                    ? "Codex not found. Install the approved OpenAI VS Code extension and sign in with ChatGPT."
                    : name == "claude"
                        ? "Claude Code not found. Install the Claude Code VS Code extension and sign in once in VS Code."
                        : "GitHub Copilot CLI not found.");
            return executable;
        }

        private string ExecuteCodex(string codex, string prompt, List<string> attachments)
        {
            VerifyTargetDocument();
            string workspace = Path.Combine(Path.GetTempPath(),
                "rhino_ai_studio_codex_" + Guid.NewGuid().ToString("N"));
            string outputPath = Path.Combine(workspace, "response.txt");

            // Automatic review keeps the workspace-write sandbox and reviews eligible approvals.
            // Per-invocation configuration: keep VS Code's saved settings and sign-in
            // unchanged. Disable the shared Rhino router; require the pinned listener.
            var args = new List<string>
            {
                "exec",
                "--approve-for-me",
                "--skip-git-repo-check",
                "--cd", workspace,
                "-c", "mcp_servers.rhino_locked={url=\"http://localhost:" + _targetPort +
                    "/\",enabled=true,required=true,startup_timeout_sec=30,tool_timeout_sec=300}"
            };
            // Only switch off a user-configured "rhino" server if one exists:
            // overriding a missing server creates an invalid entry in Codex.
            if (CodexHasServer("rhino"))
                args.AddRange(new[] { "-c", "mcp_servers.rhino.enabled=false" });
            foreach (string image in attachments)
            {
                args.Add("--image");
                args.Add(image);
            }
            args.Add("--output-last-message");
            args.Add(outputPath);
            args.Add("-");
            try
            {
                Directory.CreateDirectory(workspace);
                string scopedPrompt = "Use only the rhino_locked MCP server for this Rhino task. " +
                    "Do not use shell commands to control Rhino, launch or switch Rhino documents, " +
                    "or use other MCP servers. Allow Codex's built-in automatic reviewer to decide eligible approval requests. " +
                    "If rhino_locked is unavailable or approval is denied or unavailable, stop and report the issue. " +
                    "Do not bypass the sandbox, reviewer, organization policies or other security restrictions.\n\n" + prompt;
                var result = RunProcess(codex, args, scopedPrompt);
                if (result.exitCode != 0)
                    throw new InvalidOperationException(
                        "Codex CLI failed (exit " + result.exitCode + "). " +
                        (string.IsNullOrWhiteSpace(result.error) ? result.output : result.error));
                if (File.Exists(outputPath))
                {
                    string final = File.ReadAllText(outputPath);
                    if (!string.IsNullOrWhiteSpace(final)) return final.Trim();
                }
                if (!string.IsNullOrWhiteSpace(result.output)) return result.output.Trim();
                throw new InvalidOperationException("Codex returned no final response. Inspect Rhino before retrying.");
            }
            finally
            {
                try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                try { if (Directory.Exists(workspace)) Directory.Delete(workspace, false); } catch { }
            }
        }

        private static bool CodexHasServer(string name)
        {
            try
            {
                string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
                if (string.IsNullOrWhiteSpace(codexHome))
                    codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                string config = Path.Combine(codexHome, "config.toml");
                if (!File.Exists(config)) return false;
                return File.ReadLines(config).Any(line =>
                {
                    string t = line.Trim().Replace(" ", "");
                    return t.StartsWith("[mcp_servers." + name + "]", StringComparison.OrdinalIgnoreCase) ||
                           t.StartsWith("[mcp_servers.\"" + name + "\"]", StringComparison.OrdinalIgnoreCase) ||
                           t.StartsWith("[mcp_servers." + name + ".", StringComparison.OrdinalIgnoreCase);
                });
            }
            catch { return false; }
        }

        private string ExecuteClaude(string claude, string prompt, List<string> attachments)
        {
            VerifyTargetDocument();

            // Same pinned, document-owned listener that Copilot and Codex use.
            string configPath = Path.Combine(
                Path.GetTempPath(),
                "rhino_ai_studio_claude_mcp_" + Guid.NewGuid().ToString("N") + ".json");

            string config = System.Text.Json.JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["rhino_locked"] = new
                    {
                        type = "http",
                        url = "http://localhost:" + _targetPort + "/"
                    }
                }
            });
            File.WriteAllText(configPath, config, new UTF8Encoding(false));

            // Prompt goes through stdin: long multi-line prompts break as a
            // Windows command-line argument (especially via claude.cmd).
            var args = new List<string>
            {
                "-p",
                "--mcp-config", configPath,
                "--strict-mcp-config",
                "--output-format", "text",
                "--allowedTools", "mcp__rhino_locked", "Read"
            };

            foreach (string folder in attachments
                .Select(Path.GetDirectoryName)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                args.Add("--add-dir");
                args.Add(folder);
            }

            string scopedPrompt = "Use only the rhino_locked MCP server for this Rhino task. " +
                "Do not use shell commands to control Rhino, launch or switch Rhino documents, " +
                "or use other MCP servers. If rhino_locked is unavailable, stop and report the issue. " +
                "To view a reference image, open its file path with the Read tool.\n\n" + prompt;

            // Rhino geometry tools can be slow; give MCP calls 5 minutes.
            var env = new Dictionary<string, string>
            {
                ["MCP_TOOL_TIMEOUT"] = "300000",
                ["MCP_TIMEOUT"] = "60000"
            };

            try
            {
                var result = RunProcess(claude, args, scopedPrompt, env);

                if (result.exitCode != 0)
                    throw new InvalidOperationException(
                        "Claude Code failed (exit " + result.exitCode + "). " +
                        (string.IsNullOrWhiteSpace(result.error) ? result.output : result.error));

                return (result.output ?? "").Trim();
            }
            finally
            {
                try { if (File.Exists(configPath)) File.Delete(configPath); } catch { }
            }
        }

        private static string FindExecutable(string baseName)
        {
            string[] names =
            {
                baseName + ".exe",
                baseName + ".cmd",
                baseName + ".bat"
            };

            string path = Environment.GetEnvironmentVariable("PATH") ?? "";

            foreach (string folder in path.Split(Path.PathSeparator))
            {
                foreach (string name in names)
                {
                    try
                    {
                        string candidate = Path.Combine(folder.Trim(), name);

                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch { }
                }
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // The official VS Code extension ships its own Codex CLI.
            // Discover it at runtime so extension upgrades do not break a hardcoded path.
            if (baseName.Equals("codex", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string root in new[] {
                    Path.Combine(home, ".vscode", "extensions"),
                    Path.Combine(home, ".vscode-insiders", "extensions") })
                {
                    try
                    {
                        if (!Directory.Exists(root)) continue;
                        var dirs = Directory.GetDirectories(root, "openai.chatgpt-*")
                            .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d));
                        foreach (string dir in dirs)
                        {
                            string bin = Path.Combine(dir, "bin");
                            if (!Directory.Exists(bin)) continue;
                            string exe = Path.Combine(bin, "windows-x86_64", "codex.exe");
                            if (File.Exists(exe)) return exe;
                            string bundled = Directory.EnumerateFiles(bin, "codex.exe",
                                SearchOption.AllDirectories).FirstOrDefault();
                            if (!string.IsNullOrWhiteSpace(bundled)) return bundled;
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            // The Claude Code VS Code extension ships its own claude.exe.
            if (baseName.Equals("claude", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string root in new[] {
                    Path.Combine(home, ".vscode", "extensions"),
                    Path.Combine(home, ".vscode-insiders", "extensions") })
                {
                    try
                    {
                        if (!Directory.Exists(root)) continue;
                        var dirs = Directory.GetDirectories(root, "anthropic.claude-code-*")
                            .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d));
                        foreach (string dir in dirs)
                        {
                            string bundled = Directory.EnumerateFiles(dir, "claude.exe",
                                SearchOption.AllDirectories).FirstOrDefault();
                            if (!string.IsNullOrWhiteSpace(bundled)) return bundled;
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            string[] candidates =
            {
                Path.Combine(appData, "npm", baseName + ".cmd"),
                Path.Combine(local, "Microsoft", "WinGet", "Links", baseName + ".exe"),
                Path.Combine(home, ".local", "bin", baseName + ".exe"),
                Path.Combine(
                    local,
                    "Programs",
                    "Microsoft VS Code",
                    "bin",
                    "copilot-shim",
                    "copilot.exe"
                )
            };

            return candidates.FirstOrDefault(p => File.Exists(p) &&
                (baseName == "copilot" || !Path.GetFileName(p).Equals("copilot.exe", StringComparison.OrdinalIgnoreCase)));
        }

        private static (int exitCode, string output, string error) RunProcess(
            string executable,
            List<string> arguments, string input = null,
            Dictionary<string, string> environment = null, int timeoutMs = -1)
        {
            bool isCmd =
                executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

            var psi = new ProcessStartInfo
            {
                FileName = isCmd
                    ? (Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe")
                    : executable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input != null,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            // Codex expects UTF-8 on stdin, regardless of Windows console code page.
            // Use UTF-8 without BOM for prompts, including Unicode dimensions and symbols.
            if (input != null)
                psi.StandardInputEncoding = new UTF8Encoding(false, true);

            if (environment != null)
                foreach (var pair in environment)
                    psi.Environment[pair.Key] = pair.Value;

            if (isCmd)
            {
                psi.ArgumentList.Add("/d");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(executable);
            }

            foreach (string arg in arguments)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);

            if (process == null)
                throw new Exception("Could not start AI process.");

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (input != null)
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(true); } catch { }
                return (-999, "", "Timed out.");
            }
            string output = outputTask.GetAwaiter().GetResult();
            string error = errorTask.GetAwaiter().GetResult();

            return (process.ExitCode, output, error);
        }

        // ---------------------------------------------------------------- Connect AI
        // One-click setup through VS Code: install the provider's extension,
        // then open its sign-in. Nothing is installed outside VS Code.

        private static readonly Dictionary<string, string> VsCodeExtensionIds = new()
        {
            ["claude"] = "anthropic.claude-code",
            ["codex"] = "openai.chatgpt",
            ["copilot"] = "GitHub.copilot-chat"
        };

        private async void ConnectProvider(string provider)
        {
            if (_busy || _connecting || !VsCodeExtensionIds.ContainsKey(provider))
                return;

            _connecting = true;
            _messages.Add(("assistant", "MAI-X", "Connecting " + ProviderDisplayName(provider) +
                "... If it is not set up yet, VS Code installs its extension first (1-3 minutes, no progress shown). A sign-in window opens when it is done."));
            Render();

            string result;
            try
            {
                result = await Task.Run(() => ConnectProviderWork(provider));
            }
            catch (Exception ex)
            {
                result = "Could not connect " + ProviderDisplayName(provider) + ": " + ex.Message;
            }

            Eto.Forms.Application.Instance.AsyncInvoke(() =>
            {
                _connecting = false;
                _messages.Add(("assistant", "MAI-X", result));
                Render();
            });
        }

        private static string ConnectProviderWork(string provider)
        {
            string name = ProviderDisplayName(provider);
            string exe = FindExecutable(provider);

            if (string.IsNullOrWhiteSpace(exe))
            {
                string code = FindVsCodeCli();
                if (code == null)
                    return "VS Code was not found. Install it from https://code.visualstudio.com/download, then click Connect again.";

                var install = RunProcess(code, new List<string> { "--install-extension", VsCodeExtensionIds[provider] },
                    timeoutMs: 4 * 60 * 1000);
                if (install.exitCode == -999)
                    return "VS Code did not finish installing the " + name + " extension within 4 minutes. " +
                        "Open VS Code, install '" + VsCodeExtensionIds[provider] + "' from Extensions, then click Connect again.";
                if (install.exitCode != 0)
                    return "VS Code could not install the " + name + " extension: " +
                        (string.IsNullOrWhiteSpace(install.error) ? install.output : install.error).Trim();

                exe = FindExecutable(provider);
                if (string.IsNullOrWhiteSpace(exe))
                {
                    // Extension installed, but its command-line tool is not available yet.
                    StartDetached(code, "");
                    return name + " extension installed. VS Code is opening: sign in to " + name +
                        " there once, then send your message in MAI-X.";
                }
            }

            OpenSignIn(provider, exe);
            return "A sign-in window opened for " + name + ". " +
                (provider == "codex"
                    ? "Choose 'Sign in with ChatGPT' in the browser, then close the window."
                    : provider == "claude"
                        ? "Choose 'Claude account with subscription', finish in the browser (type /login if it does not ask), then close the window."
                        : "Sign in in the browser (type /login if it does not ask), then close the window.") +
                " After that, just send your message.";
        }

        private static string FindVsCodeCli()
        {
            foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    string candidate = Path.Combine(folder.Trim(), "code.cmd");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return new[]
            {
                Path.Combine(local, "Programs", "Microsoft VS Code", "bin", "code.cmd"),
                Path.Combine(programFiles, "Microsoft VS Code", "bin", "code.cmd")
            }.FirstOrDefault(File.Exists);
        }

        // Opens a visible console running the provider's sign-in, so the user can finish it.
        private static void OpenSignIn(string provider, string exe)
        {
            // Codex has a login command; Claude Code accepts /login as its first input.
            string args = provider == "codex" ? "login" : provider == "claude" ? "/login" : "";
            StartDetached(exe, args);
        }

        private static void StartDetached(string exe, string args)
        {
            string comspec = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            var psi = new ProcessStartInfo
            {
                FileName = comspec,
                // cmd /k ""C:\path\tool.exe" args" keeps the window open after sign-in.
                Arguments = "/k \"\"" + exe + "\" " + args + "\"",
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            Process.Start(psi)?.Dispose();
        }

        private static string ProviderDisplayName(string provider)
        {
            if (provider == "copilot")
                return "GitHub Copilot";

            if (provider == "codex")
                return "ChatGPT";

            if (provider == "claude")
                return "Claude";

            return "AI";
        }

        private bool IsProviderReady(string provider)
        {
            if (provider == "copilot")
                return !string.IsNullOrWhiteSpace(FindExecutable("copilot"));

            if (provider == "codex")
                return !string.IsNullOrWhiteSpace(FindExecutable("codex"));

            if (provider == "claude")
                return !string.IsNullOrWhiteSpace(FindExecutable("claude"));

            return false;
        }

        private string BuildMessagesHtml()
        {
            return string.Join("\n", _messages.Select(m =>
            {
                string cls = m.role == "user" ? "user" : "assistant";

                return
                    "<div class='row " + cls + "'>" +
                    "<div class='bubble'>" +
                    "<div class='name'>" + Escape(m.name) + "</div>" +
                    Escape(m.text).Replace("\n", "<br>") +
                    "</div></div>";
            }));
        }

        private string BuildAttachmentHtml()
        {
            if (_attachments.Count == 0 && !_processingAttachments)
                return "";

            var cards = new StringBuilder();

            for (int i = 0; i < _attachments.Count; i++)
            {
                var attachment = _attachments[i];
                string imageSrc = BuildDataUri(attachment.PreviewPath);

                cards.Append("<div class='attachcard'>");

                if (!string.IsNullOrWhiteSpace(imageSrc))
                {
                    cards.Append(
                        "<img class='thumb' src='" + imageSrc + "' alt='reference image'>"
                    );
                }
                else
                {
                    cards.Append("<div class='thumb fallback'>IMG</div>");
                }

                cards.Append("<div class='attachname'>" + Escape(attachment.DisplayName) + "</div>");
                cards.Append(
                    "<button class='remove' onclick='removeAttachment(" + i + ")'>×</button>"
                );
                cards.Append("</div>");
            }

            if (_processingAttachments)
            {
                cards.Append(
                    "<div class='attachcard'><div class='thumb fallback'>...</div>" +
                    "<div class='attachname'>Processing image...</div></div>"
                );
            }

            return
                "<div class='attachments'>" +
                "<div class='attachhead'><span>Reference images</span>" +
                "<button class='clearattach' onclick='clearAttachments()'>Clear all</button></div>" +
                "<div class='attachlist'>" + cards + "</div>" +
                "</div>";
        }

        private static string BuildDataUri(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return "";

                var info = new FileInfo(path);

                // Preview files are tiny. Never push a large image into the WebView.
                if (info.Length > 512L * 1024L)
                    return "";

                byte[] bytes = File.ReadAllBytes(path);

                return "data:image/png;base64," + Convert.ToBase64String(bytes);
            }
            catch
            {
                return "";
            }
        }

        private void Render()
        {
            var activeDocument = RhinoDoc.ActiveDoc;
            string documentName = _busy ? _targetDocName : activeDocument?.Name;
            int displayedPort = 0;
            try { displayedPort = _busy ? _targetPort : GetDocumentPort(activeDocument); } catch { }
            string documentStatus = displayedPort > 0
                ? "Direct document connection | PID " + Environment.ProcessId + " | Port " + displayedPort
                : "Document connection not verified";

            if (string.IsNullOrWhiteSpace(documentName))
                documentName = "Untitled";

            bool providerReady = IsProviderReady(_provider);

            string providerStateClass = providerReady ? "ready" : "setup";
            string providerStateText = providerReady
                ? ProviderDisplayName(_provider) + " ready"
                : ProviderDisplayName(_provider) + " setup needed";

            string html = """
<!doctype html>
<html>
<head>
<meta charset='utf-8'>
<style>
*{box-sizing:border-box}
html,body{height:100%;margin:0;font-family:Segoe UI,Arial,sans-serif;background:#fbfbfc;color:#202124}
button,select,textarea{font-family:inherit}
.app{height:100%;display:flex;flex-direction:column}
.top{padding:13px 12px 11px;border-bottom:1px solid #e8e8eb;background:#fff}
.brandrow{display:flex;align-items:center;gap:8px}
.logo{width:24px;height:24px;border-radius:7px;background:linear-gradient(135deg,#6c50e8,#9679ff);display:flex;align-items:center;justify-content:center;color:#fff;font-size:11px;font-weight:700}
.brand{font-size:14px;font-weight:700}
.model{font-size:9px;color:#777;margin-top:2px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.providerrow{display:flex;gap:7px;margin-top:11px}
.moderow{display:flex;gap:7px;margin-top:7px;align-items:center}
.modelabel{font-size:9px;color:#777;min-width:48px}
select{flex:1;height:34px;border:1px solid #dddde3;border-radius:8px;background:#fff;padding:0 9px;font-size:10px;outline:none}
.small{border:1px solid #e4e4e8;background:#f6f6f8;border-radius:8px;padding:7px 9px;font-size:9px;cursor:pointer}
.status{margin-top:8px;display:flex;gap:6px;align-items:center;flex-wrap:wrap}
.pill{font-size:9px;padding:5px 8px;border-radius:14px}
.on,.ready{background:#e8f7ec;color:#19763a}
.off{background:#f1f1f3;color:#666}
.setup{background:#fff2dc;color:#8b5b00}
.chat{flex:1;overflow:auto;padding:13px 11px}
.row{display:flex;margin-bottom:12px}
.row.user{justify-content:flex-end}
.bubble{max-width:90%;padding:9px 10px;border-radius:11px;background:#f0f1f3;font-size:11px;line-height:1.5;word-break:break-word}
.user .bubble{background:#eeeaff;border:1px solid #e2dbff}
.name{font-size:9px;color:#777;font-weight:650;margin-bottom:4px}
.attachments{border-top:1px solid #ececf0;background:#fff;padding:8px 10px 7px}
.attachhead{display:flex;align-items:center;justify-content:space-between;font-size:9px;color:#666;margin-bottom:6px}
.clearattach{border:0;background:transparent;color:#6c50e8;font-size:9px;cursor:pointer}
.attachlist{display:flex;gap:7px;overflow-x:auto;padding-bottom:2px}
.attachcard{position:relative;flex:0 0 82px;border:1px solid #e3e3e8;border-radius:8px;background:#fafafa;padding:4px}
.thumb{width:72px;height:52px;object-fit:cover;border-radius:5px;display:block;background:#eee}
.fallback{display:flex;align-items:center;justify-content:center;font-size:9px;color:#777}
.attachname{font-size:8px;margin-top:4px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.remove{position:absolute;top:1px;right:1px;width:18px;height:18px;border:0;border-radius:9px;background:rgba(30,30,30,.72);color:#fff;font-size:13px;line-height:16px;cursor:pointer}
.selection{padding:8px 10px;background:#f8f7ff;border-top:1px solid #e7e3f7}
.selhead{display:flex;align-items:center;justify-content:space-between;gap:6px;font-size:9px;font-weight:700;color:#5d43cf}
.selhead select{flex:0 1 105px;height:25px;font-size:9px;padding:0 4px}
.selcount{font-size:10px;color:#19763a;margin:5px 0 2px;font-weight:600}
.selitem{display:flex;flex-direction:column;font-size:10px;line-height:1.3;margin-top:4px;overflow-wrap:anywhere}
.selitem span,.selnone{font-size:9px;color:#666}
#selectionInfo{max-height:115px;overflow:auto}
.composer{padding:10px;border-top:1px solid #e7e7ea;background:#fff}
.box{border:1px solid #7257e8;border-radius:11px;padding:7px;background:#fff;box-shadow:0 0 0 2px rgba(114,87,232,.06)}
textarea{width:100%;height:72px;resize:none;border:0;outline:none;font-size:11px;line-height:1.45;background:transparent;color:#222}
.bottom{display:flex;align-items:center;gap:6px;margin-top:5px}
.hint{font-size:8px;color:#999}
.attach{border:0;background:#f1effc;color:#5d43cf;border-radius:7px;padding:7px 9px;font-size:10px;font-weight:600;cursor:pointer}
.send{margin-left:auto;border:0;background:#6549df;color:#fff;border-radius:8px;padding:7px 14px;font-size:10px;font-weight:650;cursor:pointer}
.send:disabled{opacity:.5;cursor:default}

:root{--bg:#e9ecf5;--ink:#18243e;--muted:#65748c;--card:#f4f6fb;--shadow:5px 6px 13px #cbd0df,-5px -5px 13px #fff;--blue:linear-gradient(135deg,#43b5ef,#315cf4 55%,#7643ed)}
html,body{background:var(--bg);color:var(--ink);font-size:12px}
.app{min-width:240px;height:100%}
.top{background:transparent;border:0;padding:14px 12px 9px}
.brandrow{gap:11px;min-height:47px}
.logo{width:56px;height:46px;flex:0 0 56px;border-radius:15px;background:var(--card);box-shadow:var(--shadow);color:#8192d4;padding:8px}
.logo svg{width:100%;height:100%}
.brand{font-size:20px;font-weight:750;letter-spacing:-.6px}
.model{font-size:9px;color:var(--muted)}
.providerrow{gap:9px;margin-top:15px}
select,.small{background:var(--card);border:0;border-radius:12px;box-shadow:var(--shadow);color:var(--ink);font-size:11px}
select{min-width:0;height:36px}
.small{padding:8px 10px}
.workflowrow{display:grid;grid-template-columns:repeat(5,minmax(0,1fr));gap:8px;margin:15px 0 10px}
.modebtn{min-width:0;min-height:62px;padding:8px 1px;border:0;border-radius:13px;background:var(--card);box-shadow:var(--shadow);color:#33425f;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:6px;cursor:pointer;font-size:9px}
.modebtn svg{width:21px;height:21px}
.modebtn.active{color:white;background:var(--blue);box-shadow:3px 6px 12px #9eaff0}
.modebtn:disabled{opacity:.65;cursor:default}
.moderow{margin:12px 0 8px}
.moderow select{height:28px;font-size:10px}
.status{gap:7px;margin-top:10px}.pill{font-size:9px;background:var(--card);box-shadow:2px 2px 6px #d0d5e3,-2px -2px 6px white}
.pill.on,.pill.ready{color:#198047}.pill.on:before,.pill.ready:before{content:'● ';color:#22bc65}
.chat{margin:7px 12px 10px;padding:13px 11px;min-height:45px;background:#f4f6fb;border-radius:17px;box-shadow:inset 3px 4px 9px #dce0eb,inset -3px -3px 9px white}
.row{margin-bottom:10px}.bubble{max-width:96%;background:#f8f9fc;border-radius:13px;font-size:12px;box-shadow:3px 4px 8px #dde1ed;padding:10px 11px;line-height:1.55}
.user .bubble{background:#e8edff;border:0}.name{color:#334264;font-size:10px}
.selection,.attachments{border:0;background:transparent;padding:5px 12px 8px}.selhead{color:#5366ad}
.selhead select{box-shadow:none;background:#f5f6fb}
#selectionInfo{max-height:85px}
.attachcard{background:var(--card);border:0;box-shadow:2px 3px 6px #cbd0df;border-radius:10px}
.composer{background:transparent;border:0;padding:8px 12px 15px}
.box{background:var(--card);border:0;border-radius:17px;box-shadow:var(--shadow);padding:10px}
textarea{font-size:12px;height:66px;color:var(--ink)}textarea::placeholder{color:#8190a7}
.attach{background:#f3f5fa;color:#365bd4;border-radius:10px;box-shadow:2px 3px 8px #cbd0df,-2px -2px 6px white;padding:9px}
.send{background:var(--blue);border-radius:12px;font-size:12px;padding:9px 17px;box-shadow:2px 4px 9px #9aace5}
.hint{display:none}
@media(min-width:385px){.hint{display:inline}.modebtn{font-size:11px;min-height:68px}}
@media(max-width:285px){.workflowrow{gap:4px}.modebtn{font-size:8px}.top{padding:10px 7px}.chat{margin:7px}}

</style>
</head>
<body>
<div class='app'>
  <div class='top'>
    <div class='brandrow'>
      <div class='logo'><svg viewBox='0 0 100 38' aria-hidden='true'><path fill='currentColor' d='M0.00,36.71 L1.06,37.76 L2.71,37.29 L13.06,29.18 L24.35,21.06 L33.88,15.65 L38.47,14.12 L41.18,14.00 L44.47,15.41 L47.18,18.00 L49.53,21.53 L55.29,32.24 L58.47,35.53 L60.71,36.47 L62.00,36.35 L64.12,34.82 L72.24,23.65 L74.12,21.76 L77.06,19.88 L78.94,19.29 L81.29,19.29 L89.41,21.29 L94.24,21.53 L98.24,20.35 L99.65,19.29 L99.88,18.35 L99.06,17.41 L95.65,18.12 L93.41,18.00 L92.00,17.41 L88.94,14.71 L84.71,8.71 L82.71,6.71 L80.35,5.53 L78.35,5.53 L76.12,6.59 L73.76,8.94 L67.53,19.29 L65.29,22.24 L63.18,23.65 L61.18,23.65 L59.53,22.71 L57.29,19.88 L52.71,7.76 L50.00,2.82 L47.06,0.47 L45.29,0.00 L42.82,0.12 L40.24,0.94 L36.47,3.06 L28.00,9.65 L1.06,34.94 Z'/></svg></div>
      <div style='min-width:0'>
        <div class='brand'>MAI-X</div>
        <div class='model'>Active model: __DOCUMENT__</div>
        <div class='model'>__DOC_LOCK_STATUS__</div>
      </div>
    </div>

    <div class='providerrow'>
      <select onchange='setProvider(this.value)'>
        <option value='copilot' __COPILOT_SELECTED__>GitHub Copilot</option>
        <option value='codex' __CODEX_SELECTED__>ChatGPT (Codex)</option>
        <option value='claude' __CLAUDE_SELECTED__>Claude</option>
      </select>

      <button class='small' onclick='newChat()'>New chat</button>
    </div>

    <div class='workflowrow'>
      <button type='button' class='modebtn __WORK_MODEL__' __WORK_DISABLED__ onclick="setWorkflow('model')" title='Create geometry"><svg viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'><path d='M12 2 22 7.5v9L12 22 2 16.5v-9L12 2Zm0 20V12M2 7.5 12 12l10-4.5'/></svg><span>Model</span></button>
      <button type='button' class='modebtn __WORK_ORGANIZE__' __WORK_DISABLED__ onclick="setWorkflow('organize')" title='Layers, names and groups"><svg viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'><path d='m12 3 10 5-10 5L2 8l10-5Zm-10 9 10 5 10-5M2 16l10 5 10-5'/></svg><span>Organize</span></button>
      <button type='button' class='modebtn __WORK_EDIT__' __WORK_DISABLED__ onclick="setWorkflow('edit')" title='Modify selected geometry"><svg viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'><path d='m4 18 7-10 8 5 2-9'/><circle cx='4' cy='18' r='2'/><circle cx='11' cy='8' r='2'/><circle cx='19' cy='13' r='2'/><circle cx='21' cy='4' r='2'/></svg><span>Edit</span></button>
      <button type='button' class='modebtn __WORK_ANALYZE__' __WORK_DISABLED__ onclick="setWorkflow('analyze')" title='Inspect without a repair pass"><svg viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'><circle cx='10' cy='10' r='7'/><path d='m15 15 6 6'/></svg><span>Analyze</span></button>
      <button type='button' class='modebtn __WORK_IMAGE__' __WORK_DISABLED__ onclick="setWorkflow('image')" title='Model from an image"><svg viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'><rect x='3' y='3' width='18' height='18' rx='2'/><circle cx='8' cy='8' r='2'/><path d='m3 17 6-6 5 5 3-3 4 4'/></svg><span>Image</span></button>
    </div>
    <div class='moderow'>
      <span class='modelabel'>Modeling</span>
      <select onchange='setMode(this.value)'>
        <option value='fast' __FAST_SELECTED__>Fast</option>
        <option value='pro' __PRO_SELECTED__>Pro Modeling</option>
      </select>
    </div>

    <div class='status'>
      <span class='pill __MCP_CLASS__'>__MCP_TEXT__</span>
      <span class='pill __PROVIDER_CLASS__'>__PROVIDER_TEXT__</span>
      <button class='small' onclick='startMcp()'>Launch MAI-X</button>
      <button class='small' __CONNECT_DISABLED__ onclick='connectAi()'>__CONNECT_TEXT__</button>
    </div>
  </div>

  <div id='chat' class='chat'>__MESSAGES__</div>

  <div class='selection'>
    <div class='selhead'><span>ACTIVE SELECTION</span>
      <select id='editMode' onchange='setEditMode(this.value)' __EDIT_DISABLED__>
        <option value='auto' __EDIT_AUTO__>Auto</option>
        <option value='modify' __EDIT_MODIFY__>Modify</option>
        <option value='detail' __EDIT_DETAIL__>Add Detail</option>
        <option value='replace' __EDIT_REPLACE__>Replace</option>
      </select>
    </div>
    <div id='selectionInfo'>__SELECTION_INFO__</div>
  </div>

  __ATTACHMENTS__

  <div class='composer'>
    <div class='box'>
      <textarea id='p' __WORK_DISABLED__ placeholder='__PLACEHOLDER__'>__DRAFT__</textarea>
      <div class='bottom'>
        <button class='attach' onclick='attachImage()'>＋ Image</button>
        <span class='hint'>Enter to send · Shift+Enter for new line</span>
        <button class='send' __SEND_DISABLED__ onclick='sendMessage()'>__SEND_TEXT__</button>
      </div>
    </div>
  </div>
</div>

<script>
function nav(url){var p=document.getElementById('p');window.location.href=url+(url.indexOf('?')>=0?'&':'?')+'draft='+encodeURIComponent(p?p.value:'');}
function setWorkflow(v){nav('rhinoai://workflow?value='+encodeURIComponent(v));}
function setProvider(v){nav('rhinoai://provider?value='+encodeURIComponent(v));}
function setMode(v){nav('rhinoai://mode?value='+encodeURIComponent(v));}
function setEditMode(v){nav('rhinoai://editmode?value='+encodeURIComponent(v));}
function attachImage(){nav('rhinoai://attach');}
function removeAttachment(i){nav('rhinoai://removeattachment?index='+i);}
function clearAttachments(){nav('rhinoai://clearattachments');}
function newChat(){nav('rhinoai://clear');}
function startMcp(){nav('rhinoai://mcp');}
function connectAi(){nav('rhinoai://connect');}
function sendMessage(){
  var p=document.getElementById('p');
  var t=(p.value||'').trim();
  if(!t)return;
  var edit=document.getElementById('editMode');
  nav('rhinoai://send?message='+encodeURIComponent(t)+'&edit='+encodeURIComponent(edit?edit.value:'auto')+'&workflow=__WORKFLOW__');
}
document.addEventListener('keydown',function(e){
  if(e.target && e.target.id==='p' && e.key==='Enter' && !e.shiftKey){
    e.preventDefault();
    sendMessage();
  }
});
window.addEventListener('load',function(){
  var c=document.getElementById('chat');
  if(c)c.scrollTop=c.scrollHeight;
  var p=document.getElementById('p');
  if(p)p.focus();
});
</script>
</body>
</html>
""";

            html = html
                .Replace("__WORK_MODEL__", _workflowMode == "model" ? "active" : "")
                .Replace("__WORK_ORGANIZE__", _workflowMode == "organize" ? "active" : "")
                .Replace("__WORK_EDIT__", _workflowMode == "edit" ? "active" : "")
                .Replace("__WORK_ANALYZE__", _workflowMode == "analyze" ? "active" : "")
                .Replace("__WORK_IMAGE__", _workflowMode == "image" ? "active" : "")
                .Replace("__WORKFLOW__", _workflowMode)
                .Replace("__WORK_DISABLED__", _busy ? "disabled" : "")
                .Replace("__DRAFT__", Escape(_draft))
                .Replace("__PLACEHOLDER__", _workflowMode switch { "organize" => "Tell MAI-X how to organize your model...", "edit" => "Select objects and describe the change...", "analyze" => "What should MAI-X inspect?", "image" => "Attach an image and describe the model...", _ => "What would you like to create?" })
                .Replace("__DOCUMENT__", Escape(documentName))
                .Replace("__DOC_LOCK_STATUS__", Escape(documentStatus))
                .Replace("__COPILOT_SELECTED__", _provider == "copilot" ? "selected" : "")
                .Replace("__CODEX_SELECTED__", _provider == "codex" ? "selected" : "")
                .Replace("__CLAUDE_SELECTED__", _provider == "claude" ? "selected" : "")
                .Replace("__FAST_SELECTED__", _modelingMode == "fast" ? "selected" : "")
                .Replace("__PRO_SELECTED__", _modelingMode == "pro" ? "selected" : "")
                .Replace("__MCP_CLASS__", displayedPort > 0 ? "on" : "off")
                .Replace("__MCP_TEXT__", displayedPort > 0 ? "MAI-X connected" : "MAI-X not launched")
                .Replace("__PROVIDER_CLASS__", providerStateClass)
                .Replace("__PROVIDER_TEXT__", Escape(providerStateText))
                .Replace("__CONNECT_TEXT__", _connecting ? "Connecting..." :
                    (providerReady ? "Sign in" : "Connect " + ProviderDisplayName(_provider)))
                .Replace("__CONNECT_DISABLED__", (_busy || _connecting) ? "disabled" : "")
                .Replace("__MESSAGES__", BuildMessagesHtml())
                .Replace("__ATTACHMENTS__", BuildAttachmentHtml())
                .Replace("__SELECTION_INFO__", BuildSelectionHtml())
                .Replace("__EDIT_AUTO__", _editMode == "auto" ? "selected" : "")
                .Replace("__EDIT_MODIFY__", _editMode == "modify" ? "selected" : "")
                .Replace("__EDIT_DETAIL__", _editMode == "detail" ? "selected" : "")
                .Replace("__EDIT_REPLACE__", _editMode == "replace" ? "selected" : "")
                .Replace("__EDIT_DISABLED__", _busy ? "disabled" : "")
                .Replace("__SEND_DISABLED__", (_busy || _processingAttachments) ? "disabled" : "")
                .Replace(
                    "__SEND_TEXT__",
                    _processingAttachments
                        ? "Processing image..."
                        : (_busy
                            ? (string.IsNullOrWhiteSpace(_workingStage) ? "Working..." : _workingStage)
                            : "Send")
                );

            _lastSelectionHtml = "";
            _web.LoadHtml(html);
        }

        private static string Escape(string text)
        {
            return WebUtility.HtmlEncode(text ?? "");
        }

        public void PanelShown(uint documentSerialNumber, ShowPanelReason reason)
        {
            _lastSelectionHtml = "";
            _selectionTimer.Start();
        }
        public void PanelHidden(uint documentSerialNumber, ShowPanelReason reason) { _selectionTimer.Stop(); }
        public void PanelClosing(uint documentSerialNumber, bool onCloseDocument) { _selectionTimer.Stop(); }
    }
}

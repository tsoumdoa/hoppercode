#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Grasshopper;
using Grasshopper.Kernel;
using Hopper.Core.Operations;

namespace rhino_zmq_poc;

internal sealed class GrasshopperDocumentOperations : DocumentService<GH_Document>, IDisposable
{
    private static GrasshopperDocumentOperations? _instance;
    public static GrasshopperDocumentOperations Instance => _instance ??= new();
    private readonly Dictionary<GH_Document, Action> _unsubscribe = new();
    public void Dispose() { foreach (var unsubscribe in _unsubscribe.Values) unsubscribe(); _unsubscribe.Clear(); _handles.Clear(); _instance = null; }
    private readonly Dictionary<GH_Document, string> _handles = new();
    protected override string Kind => "grasshopper";
    protected override IEnumerable<GH_Document> Documents {
        get {
            var live = Enumerable.Range(0, Instances.DocumentServer.DocumentCount).Select(i => Instances.DocumentServer[i]).ToArray();
            foreach (var stale in _handles.Keys.Except(live).ToArray()) { if (_unsubscribe.Remove(stale, out var unsubscribe)) unsubscribe(); _handles.Remove(stale); }
            return live;
        }
    }
    protected override GH_Document? Active => Instances.ActiveCanvas?.Document;
    protected override string NativeId(GH_Document doc)
    {
        if (!_handles.TryGetValue(doc, out var id)) {
            _handles[doc] = id = Guid.NewGuid().ToString("N");
            GH_Document.FilePathChangedEventHandler pathChanged = (_, _) => AgentTransaction.ObservePathChanged(doc);
            GH_Document.ModifiedChangedEventHandler modified = (_, e) => ObserveModifiedChanged(doc, e.Modified);
            GH_Document.UndoStateChangedEventHandler undo = (_, _) => AgentTransaction.AbandonExternal(doc);
            doc.FilePathChanged += pathChanged; doc.ModifiedChanged += modified; doc.UndoStateChanged += undo;
            _unsubscribe[doc] = () => { doc.FilePathChanged -= pathChanged; doc.ModifiedChanged -= modified; doc.UndoStateChanged -= undo; };
        }
        return id;
    }
    public string DocumentIdentity(GH_Document document) => Id(document);
    public string? ActiveId => Active == null ? null : Id(Active);
    protected override string? PathOf(GH_Document doc) => doc.FilePath;
    protected override bool Modified(GH_Document doc) => doc.IsModified;
    protected override void MarkModified(GH_Document doc) => doc.IsModified = true;
    protected override void EndSegmentAfterExternalSave(GH_Document doc) => AgentTransaction.ObserveSaved(doc);
    protected override string Fingerprint(GH_Document doc)
    {
        var bytes = DocumentSnapshots.Serialize(doc) ?? throw new DocumentOperationException("STATE_VALIDATION_UNAVAILABLE", "Cannot serialize all persisted Grasshopper document state.");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
    protected override string TransitionFingerprint(GH_Document doc)
    {
        return Convert.ToHexString(SHA256.HashData(TransitionContent(LiveArchive(doc))));
    }
    protected override bool FileHoldsLiveContent(GH_Document doc, string path)
    {
        try {
            var saved = new GH_IO.Serialization.GH_Archive();
            if (!saved.ReadFromFile(path)) return false;
            saved.GetRootNode.RemoveChunk("Thumbnail"); // Added by the file writer, not by the document.
            // Reading normalizes values such as null strings, so give the live content the same round trip.
            var live = new GH_IO.Serialization.GH_Archive();
            return live.Deserialize_Binary(TransitionContent(LiveArchive(doc, path)))
                && live.Serialize_Binary().AsSpan().SequenceEqual(TransitionContent(saved));
        } catch { return false; } // The caller then reports the document as unsaved.
    }
    private static GH_IO.Serialization.GH_Archive LiveArchive(GH_Document doc, string? path = null)
    {
        var archive = new GH_IO.Serialization.GH_Archive();
        if (path != null) archive.Path = path; // Some components, such as Image Sampler, write extra data when saved to a file.
        if (!archive.AppendObject(doc, "Definition"))
            throw new DocumentOperationException("STATE_VALIDATION_UNAVAILABLE", "Cannot serialize Grasshopper document content.");
        // Grasshopper drops an object whose Write throws, yet still reports success.
        var objects = archive.GetRootNode.FindChunk("Definition")?.FindChunk("DefinitionObjects");
        if (objects == null || objects.ChunkCount != objects.GetInt32("ObjectCount"))
            throw new DocumentOperationException("STATE_VALIDATION_UNAVAILABLE", "A component cannot be serialized, so saving would lose it. Fix or remove that component first.");
        return archive;
    }
    private static byte[] TransitionContent(GH_IO.Serialization.GH_Archive archive)
    {
        // SaveAs updates the persisted filename here. Ignore only that derived
        // metadata when detecting content changes made by callbacks during a save.
        var properties = archive.GetRootNode.FindChunk("Definition")?.FindChunk("DefinitionProperties") as GH_IO.Serialization.GH_Chunk
            ?? throw new DocumentOperationException("STATE_VALIDATION_UNAVAILABLE", "Grasshopper definition properties are unavailable.");
        properties.RemoveItem("Name");
        return archive.Serialize_Binary();
    }
    protected override object Settings(GH_Document doc)
    {
        var active = DocumentSession.ActiveRhinoDocumentId?.Invoke();
        var associated = doc.RhinoDocument;
        var association = associated == null ? null : $"{DocumentSession.LifecycleInstanceId}:rhino:{associated.RuntimeSerialNumber}";
        var settings = active == null ? null : DocumentSession.ReadRhinoSettings?.Invoke(active);
        var contextRevision = DocumentSession.Digest(association + "|" + active + "|" + JsonSerializer.Serialize(settings));
        return new { documentId = Id(doc), lifecycleInstanceId = DocumentSession.LifecycleInstanceId,
            settingsRevision = contextRevision, resolutionSource = settings == null ? "unresolved" : "activeRhinoDocument", associatedRhinoDocumentId = association,
            activeRhinoDocumentId = active, sourceDocumentId = active, contextMismatch = association != null && association != active,
            settings, solverEnabled = doc.Enabled,
            diagnostics = new[] { "Standard Grasshopper tolerance helpers use active Rhino context. Components and explicit tolerance inputs may use other settings." } };
    }
    public object? CurrentSettings => Active == null ? null : Settings(Active);
    protected override void FinishSegment()
    {
        DocumentSession.EnsureRhinoDocumentReady?.Invoke();
        if (Instances.ActiveCanvas == null) new Grasshopper.Plugin.GH_RhinoScriptInterface().LoadEditor();
        if (Instances.ActiveCanvas == null)
            throw new DocumentOperationException("CAPABILITY_UNAVAILABLE", "Grasshopper could not create an active canvas.");
        AgentTransaction.Reconcile();
        var result = AgentTransaction.CommitActive();
        if (result.Contains(" error:", StringComparison.OrdinalIgnoreCase)) throw new DocumentOperationException("TRANSACTION_COMPLETION_FAILED", result);
        DocumentSession.Advance(Kind, null, "idle");
    }
    protected override GH_Document Create(string? template)
    {
        if (template != null) {
            var loaded = ReadDocument(template);
            loaded.FilePath = null;
            loaded.IsModified = true;
            Instances.DocumentServer.AddDocument(loaded);
            return loaded;
        }
        var document = new GH_Document();
        Instances.DocumentServer.AddDocument(document);
        return document;
    }
    protected override GH_Document Open(string path)
    {
        var document = ReadDocument(path);
        Instances.DocumentServer.AddDocument(document);
        return document;
    }
    private static GH_Document ReadDocument(string path)
    {
        // GH_DocumentIO.Open displays archive errors and offers to install missing
        // plug-ins. Keep tool calls unattended and never register a partial load.
        var archive = new GH_IO.Serialization.GH_Archive();
        if (!archive.ReadFromFile(path) || archive.MessageCount(false, true, true) > 0)
            throw new DocumentOperationException("NATIVE_OPEN_FAILED", "Cannot read the Grasshopper archive without errors or warnings.");
        var objects = archive.GetRootNode.FindChunk("Definition")?.FindChunk("DefinitionObjects")
            ?? throw new DocumentOperationException("NATIVE_OPEN_FAILED", "The archive has no definition objects.");
        var objectCount = objects.GetInt32("ObjectCount");
        for (var i = 0; i < objectCount; i++) {
            var item = objects.FindChunk("Object", i)
                ?? throw new DocumentOperationException("NATIVE_OPEN_FAILED", "The archive is missing a definition object.");
            var id = item.GetGuid("GUID");
            if (!Instances.ComponentServer.IsObjectCached(id))
                throw new DocumentOperationException("MISSING_COMPONENTS", $"Definition requires an unavailable component: {item.GetString("Name")} ({id}). Install its plug-in before opening the definition.");
        }
        var document = new GH_Document();
        var downloadMissing = CentralSettings.TryDownloadMissingPlugins;
        try {
            CentralSettings.TryDownloadMissingPlugins = false;
            if (!archive.ExtractObject(document, "Definition") || archive.MessageCount(false, true, true) > 0 || document.Objects.Count != objectCount)
                throw new DocumentOperationException("NATIVE_OPEN_FAILED", "Grasshopper could not completely deserialize the definition. Open it manually to inspect archive warnings or missing plug-ins.");
            var missing = document.Objects.Where(obj => !Instances.ComponentServer.IsObjectCached(obj.ComponentGuid)).ToArray();
            if (missing.Length > 0)
                throw new DocumentOperationException("MISSING_COMPONENTS", "Definition requires unavailable components: " + string.Join(", ", missing.Select(obj => $"{obj.Name} ({obj.ComponentGuid})")));
            document.DestroyProxySources();
            document.FilePath = path;
            return document;
        } catch { document.Dispose(); throw; }
        finally { CentralSettings.TryDownloadMissingPlugins = downloadMissing; }
    }
    protected override void Activate(GH_Document doc)
    {
        if (Instances.ActiveCanvas == null) throw new DocumentOperationException("CAPABILITY_UNAVAILABLE", "Grasshopper has no active canvas.");
        Instances.ActiveCanvas.Document = doc;
        if (Instances.ActiveCanvas.Document != doc) throw new DocumentOperationException("ACTIVATION_FAILED", "Grasshopper did not activate the definition.");
    }
    protected override bool Write(GH_Document doc, string path)
    {
        var before = TransitionFingerprint(doc);
        var io = new GH_DocumentIO { Document = doc };
        if (!io.SaveQuiet(path)) return false;
        WrittenStamp = DocumentFiles.Stamp(path);
        doc.FilePath = path;
        try { doc.IsModified = before != TransitionFingerprint(doc); }
        catch { doc.IsModified = true; throw; }
        return true;
    }
    protected override void Close(GH_Document doc)
    {
        if (Active == doc && Instances.ActiveCanvas != null) Instances.ActiveCanvas.Document = Documents.FirstOrDefault(d => d != doc);
        Instances.DocumentServer.RemoveDocument(doc);
        if (Documents.Contains(doc)) throw new DocumentOperationException("NATIVE_CLOSE_FAILED", "Grasshopper document remains registered.");
        if (_unsubscribe.Remove(doc, out var unsubscribe)) unsubscribe();
        _handles.Remove(doc);
        doc.Dispose();
    }
}

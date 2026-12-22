// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Tybim.Private.AutoBuild;

static class Program
{
    static void Assert(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS: " + message); }
    static WallType Type(string name, double mm, int layers = 1) => new WallType { Name = name, Structure = new CompoundStructure(mm / 304.8, layers) };
    static FailureMessageAccessor Failure(params long[] ids) => new FailureMessageAccessor { Ids = ids.Select(id => new ElementId(id)).ToList() };
    static void Main()
    {
        var deferred = CadWallPlacement.CreateUnjoined(new Document(),new Line(),new ElementId(1),new ElementId(2),10);
        Assert(!deferred.JoinAllowed[0] && !deferred.JoinAllowed[1], "production wall creation disables BOTH end joins before constraints can regenerate");
        Assert(deferred.Height == 10 && deferred.Offset == 0, "deferred joins preserve requested height and base offset");
        var original = Type("RC 12cm", 120); var exact = Type("RC 15cm", 150);
        var created = new List<string>();
        var selector = new CadWallTypeSelector(new Document(), new[] { original, exact }, created);
        Assert(ReferenceEquals(selector.Select(150 / 304.8), exact), "150mm CAD reuses existing 150mm type");
        var hundred = selector.Select(100 / 304.8);
        Assert(Math.Abs(hundred.Width * 304.8 - 100) < 1e-8 && !ReferenceEquals(hundred, original), "100mm CAD duplicates a single-layer type to exact 100mm");
        Assert(Math.Abs(original.Width * 304.8 - 120) < 1e-8, "existing 120mm type is never resized");
        Assert(ReferenceEquals(hundred, selector.Select(100.2 / 304.8)) && created.Count == 1, "CAD noise reuses cached type instead of duplicating per wall");
        var multi = Type("finished wall", 160, 3);
        var fallback = new CadWallTypeSelector(new Document(), new[] { multi }, new List<string>());
        Assert(ReferenceEquals(fallback.Select(100 / 304.8), multi) && multi.Structure.LayerCount == 3, "multi-layer finish assembly is not arbitrarily resized");
        foreach (var invalid in new[] { 0d, -1d, double.NaN, double.PositiveInfinity })
        {
            try { selector.Select(invalid); throw new Exception("invalid width accepted"); }
            catch (InvalidOperationException) { Console.WriteLine("PASS: invalid CAD thickness rejected"); }
        }
        var collision = Type("TYBIM CAD 100mm - RC 12cm", 200, 3);
        var collisionSelector = new CadWallTypeSelector(new Document(), new[] { original, collision }, new List<string>());
        Assert(collisionSelector.Select(100 / 304.8).Name.EndsWith("(2)"), "existing conflicting type name is preserved");

        var owned = new HashSet<long> { 10, 11 };
        var handler = new CadWallFailureHandler(owned);
        var beforeStart = new Transaction();
        beforeStart.SetFailureHandlingOptions(beforeStart.GetFailureHandlingOptions().SetFailuresPreprocessor(handler));
        beforeStart.Start();
        Assert(beforeStart.Handler == null, "negative control reproduces Revit clearing failure options on transaction start");
        var started = new Transaction();
        CadWallFailureHandler.StartTransaction(started, handler);
        Assert(ReferenceEquals(started.Handler, handler) && started.ClearAfterRollback,
            "production transaction helper installs preprocessor AFTER Start and clears rollback messages");
        var join = Failure(10, 11); var accessor = new FailuresAccessor(join);
        Assert(handler.PreprocessFailures(accessor) == FailureProcessingResult.ProceedWithCommit && accessor.Resolved == 1, "known join error between new walls uses explicit detach resolution");
        Assert(handler.RecoveredJoins.Count == 1 && join.Resolution == FailureResolutionType.DetachElements, "join recovery records affected IDs without deleting walls");
        Assert(handler.PreprocessFailures(accessor) == FailureProcessingResult.Continue && accessor.Resolved == 1, "persistent join failure does not loop indefinitely");
        var existing = new FailuresAccessor(Failure(10, 99));
        new CadWallFailureHandler(owned).PreprocessFailures(existing);
        Assert(existing.Resolved == 0, "pre-existing elements cannot be detached by recovery");
        var unknown = Failure(10, 11); unknown.Definition = new FailureDefinitionId("other-error");
        var unknownAccessor = new FailuresAccessor(unknown);
        new CadWallFailureHandler(owned).PreprocessFailures(unknownAccessor);
        Assert(unknownAccessor.Resolved == 0, "unrelated errors remain for normal rollback");
        var unsupported = Failure(10, 11); unsupported.CanDetach = false;
        var unsupportedAccessor = new FailuresAccessor(unsupported);
        new CadWallFailureHandler(owned).PreprocessFailures(unsupportedAccessor);
        Assert(unsupportedAccessor.Resolved == 0, "delete-only or unsupported resolutions are never used");
        var blocked = new FailuresAccessor(Failure(10, 11)) { Permitted = false };
        new CadWallFailureHandler(owned).PreprocessFailures(blocked);
        Assert(blocked.Resolved == 0, "Revit resolution permission is respected");
        var extra = Failure(10, 11); extra.Additional.Add(new ElementId(99));
        var extraAccessor = new FailuresAccessor(extra);
        new CadWallFailureHandler(owned).PreprocessFailures(extraAccessor);
        Assert(extraAccessor.Resolved == 0, "additional pre-existing elements prevent detach");
    }
}

// Minimal Revit contract doubles: test selection/lifecycle and recovery decisions.
// Real API signatures are checked by the full Revit 2025 build; geometry needs Revit acceptance testing.
namespace Autodesk.Revit.DB
{
    public sealed class Line { }
    public sealed class Wall
    {
        public bool[] JoinAllowed = new[] {true,true}; public double Height,Offset;
        public static Wall Create(Document doc,Line axis,ElementId type,ElementId level,double height,double offset,bool flip,bool structural)
            =>new Wall {Height=height,Offset=offset};
    }
    public static class WallUtils { public static void DisallowWallJoinAtEnd(Wall wall,int end) {wall.JoinAllowed[end]=false;} }
    public sealed class Document { }
    public enum WallKind { Basic, Curtain }
    public enum TransactionStatus { Started, Committed, RolledBack }
    public sealed class SubTransaction : IDisposable
    {
        TransactionStatus state; public SubTransaction(Document doc) { }
        public void Start() { state = TransactionStatus.Started; }
        public TransactionStatus Commit() => state = TransactionStatus.Committed;
        public void RollBack() { state = TransactionStatus.RolledBack; }
        public TransactionStatus GetStatus() => state; public void Dispose() { }
    }
    public sealed class FailureHandlingOptions
    {
        public IFailuresPreprocessor Handler; public bool Clear;
        public FailureHandlingOptions SetFailuresPreprocessor(IFailuresPreprocessor handler) { Handler = handler; return this; }
        public FailureHandlingOptions SetClearAfterRollback(bool clear) { Clear = clear; return this; }
    }
    public sealed class Transaction
    {
        public IFailuresPreprocessor Handler; public bool ClearAfterRollback;
        public TransactionStatus Start() { Handler = null; ClearAfterRollback = false; return TransactionStatus.Started; }
        public FailureHandlingOptions GetFailureHandlingOptions() => new FailureHandlingOptions { Handler = Handler, Clear = ClearAfterRollback };
        public void SetFailureHandlingOptions(FailureHandlingOptions options) { Handler = options.Handler; ClearAfterRollback = options.Clear; }
    }
    public sealed class CompoundStructure
    {
        double width; public int LayerCount; public bool IsVerticallyCompound;
        public CompoundStructure(double width, int layers) { this.width = width; LayerCount = layers; }
        public double GetLayerWidth(int index) => width;
        public void SetLayerWidth(int index, double value) { width = value; }
        public CompoundStructure Clone() => new CompoundStructure(width, LayerCount) { IsVerticallyCompound = IsVerticallyCompound };
    }
    public sealed class WallType
    {
        public string Name; public WallKind Kind; public CompoundStructure Structure;
        public double Width => Structure.GetLayerWidth(0);
        public CompoundStructure GetCompoundStructure() => Structure.Clone();
        public void SetCompoundStructure(CompoundStructure value) { Structure = value; }
        public object Duplicate(string name) => new WallType { Name = name, Kind = Kind, Structure = Structure.Clone() };
    }
    public sealed class ElementId { public long Value; public ElementId(long id) { Value = id; } }
    public sealed class FailureDefinitionId
    {
        readonly string name; public FailureDefinitionId(string name) { this.name = name; }
        public override bool Equals(object obj) => obj is FailureDefinitionId other && name == other.name;
        public override int GetHashCode() => name.GetHashCode();
    }
    public static class BuiltInFailures { public static class JoinElementsFailures { public static readonly FailureDefinitionId CannotKeepJoined = new FailureDefinitionId("join"); } }
    public enum FailureSeverity { Warning, Error }
    public enum FailureResolutionType { DetachElements }
    public enum FailureProcessingResult { Continue, ProceedWithCommit }
    public interface IFailuresPreprocessor { FailureProcessingResult PreprocessFailures(FailuresAccessor accessor); }
    public sealed class FailureMessageAccessor
    {
        public List<ElementId> Ids = new List<ElementId>(), Additional = new List<ElementId>();
        public FailureDefinitionId Definition = BuiltInFailures.JoinElementsFailures.CannotKeepJoined;
        public bool CanDetach = true; public FailureResolutionType Resolution;
        public FailureSeverity GetSeverity() => FailureSeverity.Error;
        public FailureDefinitionId GetFailureDefinitionId() => Definition;
        public IEnumerable<ElementId> GetFailingElementIds() => Ids;
        public IEnumerable<ElementId> GetAdditionalElementIds() => Additional;
        public bool HasResolutionOfType(FailureResolutionType resolution) => CanDetach;
        public void SetCurrentResolutionType(FailureResolutionType resolution) { Resolution = resolution; }
    }
    public sealed class FailuresAccessor
    {
        readonly FailureMessageAccessor failure; public int Resolved; public bool Permitted = true;
        public FailuresAccessor(FailureMessageAccessor failure) { this.failure = failure; }
        public IEnumerable<FailureMessageAccessor> GetFailureMessages() => new[] { failure };
        public void DeleteWarning(FailureMessageAccessor failure) { }
        public bool IsFailureResolutionPermitted(FailureMessageAccessor failure, FailureResolutionType type) => Permitted;
        public void ResolveFailure(FailureMessageAccessor failure) { Resolved++; }
    }
}

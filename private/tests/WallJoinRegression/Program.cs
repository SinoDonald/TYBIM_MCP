// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using Tybim.Private.AutoBuild;
using Tybim.Private.AutoBuild.Models;
using Tybim.Private.Common;

static class Program
{
    static void Check(bool ok,string text){if(!ok)throw new Exception(text);Console.WriteLine("PASS: "+text);}
    static JObject Request(string mode="geometry",int max=1000)=>JObject.FromObject(new {wallIds=new[]{"10","20","30"},mode,maxPairs=max,captureLimit=0});
    static void Main()
    {
        var doc=new Document(); foreach(var id in new long[]{10,20,30})doc.Walls.Add(new Wall(doc,id));
        var app=new UIApplication(doc);
        var result=(ExtensionResult<WallJoinResult>)CadWallJoinCommand.Execute(app,Request());
        Check(!result.Success && result.Response.JoinedPairs==2 && result.Response.FailedPairs==1,"second pair failure does not undo first pair or prevent third pair");
        Check(doc.Joined.SetEquals(new[]{"10,20","20,30"}) && doc.Walls.Count==3,"pair rollback preserves original walls and prior successful joins");
        Check(doc.UndoNames.SequenceEqual(new[]{"自動接合"}),"successful wall pairs share one undo entry despite a failed pair");
        Check(result.Response.Issues.Single().WallIds.SequenceEqual(new[]{"10","30"}),"failure report names the surviving wall pair");
        Check(result.Response.Issues.Single().LocationMm.Length==3 && result.Response.Issues.Single().FailureIds.Count==1,"failure includes coordinates and native failure ID");
        Check(CadWallDiagnostics.Called==1,"failed pairs reach screenshot/report capture after all pair transactions close");
        var again=(ExtensionResult<WallJoinResult>)CadWallJoinCommand.Execute(app,Request());
        Check(again.Response.AlreadyJoinedPairs==2 && again.Response.JoinedPairs==0,"already joined pairs are skipped without rejoining");
        Check(doc.UndoNames.Count==1,"failed and skipped pairs add no undo entries");
        var snapshot=doc.Joined.ToArray();
        try{CadWallJoinCommand.Execute(app,Request(max:1));throw new Exception("limit was ignored");}catch(InvalidOperationException){}
        Check(doc.Joined.SetEquals(snapshot),"candidate limit rejects before making changes");
        var ends=(ExtensionResult<WallJoinResult>)CadWallJoinCommand.Execute(app,Request("wallEnds"));
        Check(ends.Response.JoinedPairs==0 && ends.Response.FailedPairs==3,"allowing an end without actual end joining is reported as failure");
        Check(doc.Walls.All(w=>!w.Ends[0]&&!w.Ends[1]),"failed end-join trials restore original disabled ends");
        doc.Joined.Clear();
        var automatic=(ExtensionResult<WallJoinResult>)CadWallJoinCommand.Execute(app,Request("auto"));
        Check(automatic.Response.JoinedPairs==2 && automatic.Response.GeometryJoinedPairs==2 && automatic.Response.FailedPairs==1,"auto mode falls back to geometry after end joining fails and keeps other successful pairs");
        Check(doc.Walls.All(w=>!w.Ends[0]&&!w.Ends[1]),"geometry fallback does not retain failed end enable trials");
        var native=(ExtensionResult<AutoJoinResult>)AutoJoinCommand.Execute(app,JObject.FromObject(new {elementIds=new[]{"10","20","30"},captureLimit=0}));
        Check(native.Response.AlreadyJoinedPairs==2 && native.Response.FailedPairs==1 && native.Response.Issues.Single().ElementIds.Count==2,"generic auto join preserves existing joins and reports failed pair element IDs");
        var unjoin=(ExtensionResult<AutoJoinResult>)AutoJoinCommand.Execute(app,JObject.FromObject(new {elementIds=new[]{"10","20","30"},action="unjoin",captureLimit=0}));
        Check(unjoin.Success && unjoin.Response.CompletedPairs==2 && doc.Joined.Count==0 && doc.Walls.Count==3,"generic unjoin removes only existing joins and preserves elements");
        Check(doc.UndoNames.Last()=="自動取消接合","generic unjoin batch has one undo name");
        foreach(var request in new[]{new JObject(),JObject.FromObject(new{hostCategory="walls"}),JObject.FromObject(new{elementIds=new[]{"10","20"},hostCategory="walls",targetCategories=new[]{"walls"}}),JObject.FromObject(new{elementIds=new[]{"10","999"}})})
        {
            bool refused=false;try{AutoJoinCommand.Execute(app,request);}catch(InvalidOperationException){refused=true;}
            Check(refused && doc.Joined.Count==0,"invalid or ambiguous generic scope is rejected before modifications");
        }
        var scoped=(ExtensionResult<AutoJoinResult>)AutoJoinCommand.Execute(app,JObject.FromObject(new{hostCategory="walls",targetCategories=new[]{"walls"},captureLimit=0}));
        Check(scoped.Response.CandidatePairs==3 && scoped.Response.CompletedPairs==2 && scoped.Response.FailedPairs==1,"active-view category scope deduplicates pairs and preserves partial success");
        var endDoc=new Document{MakeEndConnections=true};endDoc.Walls.Add(new Wall(endDoc,70){Width=.1});endDoc.Walls.Add(new Wall(endDoc,80){Width=.1});endDoc.Walls[1].Location.Curve.EndX=.2;
        var endApp=new UIApplication(endDoc);var endRequest=JObject.FromObject(new{wallIds=new[]{"70","80"},mode="auto",captureLimit=0});
        var connected=(ExtensionResult<WallJoinResult>)CadWallJoinCommand.Execute(endApp,endRequest);
        Check(connected.Success && connected.Response.WallEndJoinedPairs==1 && endDoc.Joined.Count==0,"successful end joins stop fallback without unnecessary geometry joins");
        Check(!endDoc.Walls[0].Ends[1],"end near infinite axis extension but far from bounded segment stays disabled");
        endRequest["mode"]="geometry";connected=(ExtensionResult<WallJoinResult>)CadWallJoinCommand.Execute(endApp,endRequest);
        Check(connected.Response.GeometryJoinedPairs==1 && endDoc.Joined.Contains("70,80"),"explicit geometry mode does not incorrectly skip an end-only joined pair");
        doc.Extra.Add(new Floor(40));
        var floorRequest=JObject.FromObject(new{elementIds=new[]{"20","40"},floorPriority="floorCuts",captureLimit=0});
        var floor=(ExtensionResult<AutoJoinResult>)AutoJoinCommand.Execute(app,floorRequest);
        Check(floor.Success && doc.FloorCuts.Contains("20,40"),"floor cutting priority is applied explicitly after joining");
        floor=(ExtensionResult<AutoJoinResult>)AutoJoinCommand.Execute(app,floorRequest);
        Check(floor.Response.AlreadyJoinedPairs==1 && doc.FloorCuts.Contains("20,40"),"repeating floor priority does not toggle cutting order");
        floorRequest["floorPriority"]="otherCutsFloor";AutoJoinCommand.Execute(app,floorRequest);
        Check(!doc.FloorCuts.Contains("20,40") && doc.Joined.Contains("20,40"),"cutting order can change without unjoining or deleting elements");

    }
}
namespace Autodesk.Revit.UI {public sealed class UIApplication {public UIDocument ActiveUIDocument;public UIApplication(Document d){ActiveUIDocument=new UIDocument{Document=d};}} public sealed class UIDocument{public Document Document;}}
namespace Tybim.Private.Common {public static class ElementIdHelper{public static ElementId FromLong(long n)=>new ElementId(n);}}
namespace Tybim.Private.AutoBuild
{
    internal static class CadWallDiagnostics
    {
        public static int Called;
        internal static void Capture(UIApplication app,List<WallIssue> issues,List<string> images,List<string> notes,int limit,out string report){Called++;report=null;}
    }
}
namespace Autodesk.Revit.DB
{
    public sealed class XYZ
    {
        public double X,Y,Z; public XYZ(double x,double y,double z){X=x;Y=y;Z=z;}
        public static XYZ operator +(XYZ a,XYZ b)=>new XYZ(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
        public static XYZ operator *(XYZ a,double n)=>new XYZ(a.X*n,a.Y*n,a.Z*n);
        public double DistanceTo(XYZ p)=>Math.Sqrt(Math.Pow(X-p.X,2)+Math.Pow(Y-p.Y,2)+Math.Pow(Z-p.Z,2));
    }
    public sealed class BoundingBoxXYZ{public XYZ Min=new XYZ(0,0,0),Max=new XYZ(1,1,1);}
    public sealed class ElementId
    {
        public long Value;public ElementId(long n){Value=n;} public override string ToString()=>Value.ToString();
        public override bool Equals(object o)=>o is ElementId id&&id.Value==Value;public override int GetHashCode()=>Value.GetHashCode();
        public static bool operator ==(ElementId a,ElementId b)=>Equals(a,b);public static bool operator !=(ElementId a,ElementId b)=>!Equals(a,b);
    }
    public enum BuiltInCategory{OST_Walls=-2000011,OST_Columns=-2000100,OST_StructuralColumns=-2001330,OST_StructuralFraming=-2001320,OST_Floors=-2000032}
    public sealed class Category{public ElementId Id;}
    public class Element{public ElementId Id;public Category Category;public BoundingBoxXYZ get_BoundingBox(object view)=>new BoundingBoxXYZ();}
    public sealed class Floor:Element{public Floor(long id){Id=new ElementId(id);Category=new Category{Id=new ElementId((long)BuiltInCategory.OST_Floors)};}}
    public enum WallKind{Basic}
    public sealed class WallType{public WallKind Kind=WallKind.Basic;}
    public sealed class Wall:Element
    {
        public Document Doc;public WallType WallType=new WallType();public double Width=1;public ElementId LevelId=new ElementId(1);
        public LocationCurve Location=new LocationCurve();public bool[] Ends=new[]{false,false};
        public Wall(Document d,long id){Doc=d;Id=new ElementId(id);Category=new Category{Id=new ElementId((long)BuiltInCategory.OST_Walls)};}
    }
    public sealed class Projection{public XYZ XYZPoint=new XYZ(0,0,0);public double Parameter;}
    public sealed class Curve{public double EndX=1;public XYZ GetEndPoint(int end)=>new XYZ(end*EndX,0,0);public bool IsInside(double p)=>p>=0&&p<=EndX;public Projection Project(XYZ point)=>new Projection{Parameter=point.X,XYZPoint=new XYZ(point.X,0,0)};}
    public sealed class LocationCurve{public Curve Curve=new Curve();public IEnumerable<Element> Neighbours=Array.Empty<Element>();public IEnumerable<Element> get_ElementsAtJoin(int end)=>Neighbours;}
    public static class WallUtils{public static void AllowWallJoinAtEnd(Wall w,int end){w.Ends[end]=true;}}
    public sealed class Document
    {
        public List<string> UndoNames=new List<string>();
        public Element ActiveView=new Element{Id=new ElementId(1)};public List<Element> Extra=new List<Element>();public HashSet<string> FloorCuts=new HashSet<string>();public List<Wall> Walls=new List<Wall>();public HashSet<string> Joined=new HashSet<string>();public bool PendingError,MakeEndConnections;
        public Element GetElement(ElementId id)=>Walls.Cast<Element>().Concat(Extra).FirstOrDefault(w=>w.Id==id);public void Regenerate(){if(MakeEndConnections&&Walls.All(w=>w.Ends.Any(e=>e)))foreach(var wall in Walls)wall.Location.Neighbours=Walls.Where(w=>w!=wall).Cast<Element>().ToArray();}
    }
    public sealed class FilteredElementCollector:IEnumerable<Element>
    {
        readonly Document doc;public FilteredElementCollector(Document d){doc=d;}public FilteredElementCollector(Document d,ElementId view){doc=d;} public FilteredElementCollector WhereElementIsNotElementType()=>this; public FilteredElementCollector OfClass(Type t)=>this;
        public IEnumerator<Element> GetEnumerator()=>doc.Walls.Cast<Element>().Concat(doc.Extra).GetEnumerator();IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
    }
    public static class JoinGeometryUtils
    {
        static string Key(Element a,Element b)=>string.Join(",",new[]{a.Id.Value,b.Id.Value}.OrderBy(n=>n));
        public static bool AreElementsJoined(Document d,Element a,Element b)=>d.Joined.Contains(Key(a,b));
        public static void UnjoinGeometry(Document d,Element a,Element b){d.Joined.Remove(Key(a,b));}
        public static bool IsCuttingElementInJoin(Document d,Element a,Element b)=>d.FloorCuts.Contains(Key(a,b));
        public static void SwitchJoinOrder(Document d,Element a,Element b){var key=Key(a,b);if(!d.FloorCuts.Add(key))d.FloorCuts.Remove(key);}
        public static void JoinGeometry(Document d,Element a,Element b){var key=Key(a,b);d.Joined.Add(key);if(key=="10,30")d.PendingError=true;}
    }
    public enum TransactionStatus{Started,Committed,RolledBack}
    public enum FailureSeverity{Warning,Error}
    public enum FailureProcessingResult{Continue,ProceedWithRollBack}
    public interface IFailuresPreprocessor{FailureProcessingResult PreprocessFailures(FailuresAccessor accessor);}
    public sealed class FailureDefinitionId{public Guid Guid=Guid.Parse("00000000-0000-0000-0000-000000000001");}
    public sealed class FailureMessageAccessor{public FailureSeverity GetSeverity()=>FailureSeverity.Error;public string GetDescriptionText()=>"test join failure";public FailureDefinitionId GetFailureDefinitionId()=>new FailureDefinitionId();}
    public sealed class FailuresAccessor{public IEnumerable<FailureMessageAccessor> GetFailureMessages()=>new[]{new FailureMessageAccessor()};public void DeleteWarning(FailureMessageAccessor f){}}
    public sealed class FailureHandlingOptions
    {
        public IFailuresPreprocessor Handler;public FailureHandlingOptions SetFailuresPreprocessor(IFailuresPreprocessor h){Handler=h;return this;}
        public FailureHandlingOptions SetClearAfterRollback(bool b)=>this;
    }
    public sealed class Transaction:IDisposable
    {
        readonly string name;
        readonly Document doc;HashSet<string> before,cuts;bool[][] ends;TransactionStatus status;FailureHandlingOptions options=new FailureHandlingOptions();
        public Transaction(Document d,string n){doc=d;name=n;}
        public void Start(){before=new HashSet<string>(doc.Joined);cuts=new HashSet<string>(doc.FloorCuts);ends=doc.Walls.Select(w=>w.Ends.ToArray()).ToArray();status=TransactionStatus.Started;options=new FailureHandlingOptions();}
        public FailureHandlingOptions GetFailureHandlingOptions()=>options;public void SetFailureHandlingOptions(FailureHandlingOptions o){options=o;}
        public TransactionStatus GetStatus()=>status;
        public TransactionStatus Commit(){if(doc.PendingError&&options.Handler?.PreprocessFailures(new FailuresAccessor())==FailureProcessingResult.ProceedWithRollBack){RollBack();return status;}doc.UndoNames.Add(name);return status=TransactionStatus.Committed;}
        public void RollBack(){doc.Joined=before;doc.FloorCuts=cuts;for(int i=0;i<ends.Length;i++)doc.Walls[i].Ends=ends[i];doc.PendingError=false;status=TransactionStatus.RolledBack;}
        public void Dispose(){if(status==TransactionStatus.Started)RollBack();}
    }
    public sealed class TransactionGroup:IDisposable
    {
        readonly Document doc;
        readonly string name;
        Transaction snapshot;
        int undoStart;
        bool open;
        public TransactionGroup(Document document,string title){doc=document;name=title;}
        public TransactionStatus Start()
        {
            undoStart=doc.UndoNames.Count;
            snapshot=new Transaction(doc,name);
            snapshot.Start();
            open=true;
            return TransactionStatus.Started;
        }
        public TransactionStatus Assimilate()
        {
            int count=doc.UndoNames.Count-undoStart;
            doc.UndoNames.RemoveRange(undoStart,count);
            if(count>0)doc.UndoNames.Add(name);
            open=false;
            return TransactionStatus.Committed;
        }
        public void Dispose()
        {
            if(!open)return;
            snapshot.RollBack();
            doc.UndoNames.RemoveRange(undoStart,doc.UndoNames.Count-undoStart);
        }
    }
}
namespace Autodesk.Revit.Exceptions
{
    public sealed class RegenerationFailedException : System.Exception { }
    public sealed class OperationCanceledException : System.OperationCanceledException { }
}
namespace Autodesk.Revit.DB
{
    public static class BuiltInFailures
    {
        public static class JoinElementsFailures
        {
            public static readonly FailureDefinitionId JoiningDisjointWarn = new FailureDefinitionId();
            public static readonly FailureDefinitionId CannotJoinElementsWarn = new FailureDefinitionId();
            public static readonly FailureDefinitionId CannotKeepJoined = new FailureDefinitionId();
        }
    }
}

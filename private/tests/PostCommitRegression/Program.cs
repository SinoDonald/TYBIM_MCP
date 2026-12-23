// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using Tybim.Revit.Commands;

static class Program
{
    static void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS: "+label);}
    static JObject Request(char id)=>new JObject{["documentId"]="doc",["operationId"]=new string(id,32)};
    static JObject Result(object value)=>JObject.FromObject(value);
    static void Main()
    {
        var app=new UIApplication();var doc=app.ActiveUIDocument.Document;int calls=0,posts=0;
        UpstreamCommand.RegisterExtension("private.fixture",false,(a,p)=>{calls++;doc.Walls++;return new{success=true};});
        UpstreamCommand.RegisterAfterCommit("private.fixture",(a,p,r)=>
        {
            posts++;
            Check(doc.GroupCommitted && doc.GroupDisposed && !doc.GroupOpen,"post-commit executes only after creation group commits and disposes");
            Check(app.Application.Handlers==0,"global atomic rollback handler is removed before optional joining");
            throw new InvalidOperationException("join failed after creating walls");
        });
        var command=new UpstreamCommand("private.fixture");
        var result=Result(command.Execute(app,Request('a')));
        Check(result.Value<string>("status")=="completed" && result.Value<bool>("modelChangesCommitted") && doc.Walls==1,"post-commit exception reports committed model and keeps original wall");
        Check(result.Value<string>("postProcessingError").Contains("join failed"),"post-commit failure is visible instead of reported as rollback");
        var again=Result(command.Execute(app,Request('a')));
        Check(calls==1 && posts==1 && JToken.DeepEquals(result,again),"same operation ID returns stored post-commit outcome without recreating walls");
        UpstreamCommand.RegisterAfterCommit("private.fixture",(a,p,r)=>new{success=true,joinFailures=1});
        result=Result(command.Execute(app,Request('b')));
        Check(result["result"].Value<int>("joinFailures")==1 && doc.Walls==2,"partial join details survive in committed creation result");
        UpstreamCommand.RegisterExtension("private.reject",false,(a,p)=>{doc.Walls++;return new{success=false};});
        UpstreamCommand.RegisterAfterCommit("private.reject",(a,p,r)=>throw new Exception("must not run"));
        result=Result(new UpstreamCommand("private.reject").Execute(app,Request('c')));
        Check(result.Value<string>("status")=="rolledBack" && doc.Walls==2,"failed creation rolls back and never invokes post-commit callback");
        UpstreamCommand.RegisterExtension("private.auto_join",false,(a,p)=>
        {
            Check(!doc.GroupOpen && app.Application.Handlers==0,"standalone join owns its pair transactions without outer atomic group");
            return new{success=false,completedPairs=1,failedPairs=1};
        });
        result=Result(new UpstreamCommand("private.auto_join").Execute(app,Request('d')));
        Check(result.Value<string>("status")=="failed" && result.Value<bool>("partialChangesMayRemain"),"standalone partial failure explicitly reports retained changes");
    }
}
namespace Tybim.Revit.Commands
{
    public interface IRevitCommand{string Name{get;}object Execute(UIApplication a,JObject p);}
    public sealed class CommandRegistry{public void Register(IRevitCommand c){}}
    public static class DoorPlacement{public static string Required(JObject p,string n)=>p.Value<string>(n)??throw new Exception(n);}
    public static class Context{public static Document Document(UIApplication a,JObject p)=>a.ActiveUIDocument.Document;public static string Id(Document d)=>"doc";}
}
namespace RevitMCPSDK.API.Base
{
    public abstract class ExternalEventCommandBase:IDisposable
    {protected ExternalEventCommandBase(IExternalEventHandler h,UIApplication a){}public abstract string CommandName{get;}public abstract object Execute(JObject p,string id);public void Dispose(){}}
}
namespace Tybim.Revit.Upstream
{
    public static class UpstreamCatalog{public static Dictionary<string,Func<UIApplication,RevitMCPSDK.API.Base.ExternalEventCommandBase>> Factories=new();}
}
namespace Tybim.Revit.Study
{
    public static class StudyCatalog{public static bool ExperimentalEnabled=false;public static HashSet<string> Experimental=new();public static Dictionary<string,bool> Commands=new();public static HashSet<string> ExternalEffects=new();public static bool ApplicationScoped(string n)=>false;}
    public sealed class StudyCommand:RevitMCPSDK.API.Base.ExternalEventCommandBase
    {public StudyCommand(UIApplication a,string n):base(null,a){}public override string CommandName=>"study";public override object Execute(JObject p,string id)=>null;}
}
namespace Autodesk.Revit.UI
{
    public interface IExternalEventHandler{void Execute(UIApplication a);string GetName();}
    public sealed class UIApplication{public UIDocument ActiveUIDocument=new();public FakeApplication Application=new();}
    public sealed class UIDocument{public Document Document=new();}
    public sealed class FakeApplication
    {public int Handlers;public event EventHandler<FailuresProcessingEventArgs> FailuresProcessing{add{Handlers++;}remove{Handlers--;}}}
}
namespace Autodesk.Revit.DB
{
    public sealed class Document{public bool IsFamilyDocument,IsReadOnly,IsModifiable,GroupOpen,GroupCommitted,GroupDisposed;public int Walls;}
    public enum TransactionStatus{Started,Committed,RolledBack}
    public enum FailureProcessingResult{ProceedWithRollBack}
    public sealed class TransactionGroup:IDisposable
    {
        readonly Document doc;int before;TransactionStatus status;
        public TransactionGroup(Document d,string n){doc=d;}
        public TransactionStatus Start(){before=doc.Walls;doc.GroupOpen=true;doc.GroupCommitted=doc.GroupDisposed=false;return status=TransactionStatus.Started;}
        public TransactionStatus Assimilate(){doc.GroupOpen=false;doc.GroupCommitted=true;return status=TransactionStatus.Committed;}
        public TransactionStatus GetStatus()=>status;
        public void RollBack(){doc.Walls=before;doc.GroupOpen=false;status=TransactionStatus.RolledBack;}
        public void Dispose(){doc.GroupDisposed=true;}
    }
    public sealed class ElementId{public long Value;}
    public sealed class FakeFailure{public string GetDescriptionText()=>"failure";public object GetSeverity()=>"Error";public IEnumerable<ElementId> GetFailingElementIds()=>Array.Empty<ElementId>();}
    public sealed class FakeOptions{public FakeOptions SetClearAfterRollback(bool v)=>this;}
    public sealed class FakeAccessor{public Document GetDocument()=>null;public List<FakeFailure> GetFailureMessages()=>new();public FakeOptions GetFailureHandlingOptions()=>new();public void SetFailureHandlingOptions(FakeOptions o){}}
}
namespace Autodesk.Revit.DB.Events
{
    public sealed class FailuresProcessingEventArgs:EventArgs{public FakeAccessor GetFailuresAccessor()=>new();public void SetProcessingResult(FailureProcessingResult r){}}
}

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
namespace CodexReset.Core;
public sealed class AutoContinueEngine(Action<string>? wakeQueuedThread = null)
{
 readonly HashSet<string> _handled=[];
 readonly Dictionary<string,(Task<JsonElement> Task,int Version,bool Queued)> _starting=[];
 readonly Dictionary<string,int> _versions=[];
 readonly Dictionary<string,Task> _directRuns=[];
 public bool HasActiveContinuations=>_directRuns.Values.Any(task=>!task.IsCompleted);
 public Task WaitForDirectContinuationAsync(string threadId)=>_directRuns.GetValueOrDefault(threadId,Task.CompletedTask);
 public string? LastError { get; private set; }
 public string? LastDeliveryMessage { get; private set; }
 public bool AlreadyHandled(string id)=>_handled.Contains(id);
 public void BeginContinuation(string threadId){_versions[threadId]=_versions.GetValueOrDefault(threadId)+1;_handled.Remove(threadId);}

 public async Task<bool> ContinueAsync(AppServerClient client,string threadId,string command,CancellationToken ct=default,Func<CancellationToken,Task<bool>>? canStart=null)
 {
  LastError=null;
  LastDeliveryMessage=null;
  if(_handled.Contains(threadId))return true;
  using var request=CancellationTokenSource.CreateLinkedTokenSource(ct);
  request.CancelAfter(TimeSpan.FromSeconds(30));
  var stage="恢复对话";
  var queue=wakeQueuedThread is not null;
  try
  {
   while(true)
   {
    if(!_starting.TryGetValue(threadId,out var start))
    {
     Task<JsonElement>? resume=null;
     Task<JsonElement>? submission=null;
     TurnCompletion? completion=null;
     if(!queue)
     {
      stage="等待上次续作释放对话";
      await WaitForDirectContinuationAsync(threadId).WaitAsync(request.Token);
      stage="恢复对话";
      resume=client.RequestAsync("thread/resume",new{threadId,excludeTurns=true});
     }
     try
     {
      if(resume is not null)await resume.WaitAsync(request.Token);
      if(canStart is not null&&!await canStart(request.Token))
      {
       LastError="当前发送条件不再满足，已取消尚未发送的指令";
       return false;
      }
      request.Token.ThrowIfCancellationRequested();
      stage=queue?"提交桌面队列":"发送续作指令";
      var input=new[]{new{type="text",text=command}};
      object parameters=queue?new{threadId,clientUserMessageId=Guid.NewGuid().ToString(),input}:new{threadId,input};
      if(resume is not null)completion=new TurnCompletion(client,threadId);
      // 等待超时只停止等待，保留原请求及回执，避免后台已接受指令时重复发送。
      submission=client.RequestAsync(queue?"thread/queue/add":"turn/start",parameters);
      start=(submission,_versions.GetValueOrDefault(threadId),queue);
      _starting[threadId]=start;
     }
     finally
     {
      // 独立跟踪此次恢复，即使调用方停止等待，也在后台完成后释放订阅。
      if(resume is not null)_directRuns[threadId]=ReleaseDirectThreadAsync(client,threadId,resume,submission,completion);
     }
    }
    else stage="确认续作指令";
    JsonElement result;
    try{result=await start.Task.WaitAsync(request.Token);}
    catch(AppServerRpcException error) when(start.Queued&&QueueUnsupported(error))
    {
     _starting.Remove(threadId);
     queue=false;
     continue;
    }
    if(start.Queued)
    {
     var queueId=result.GetProperty("queuedSubmission").GetProperty("id").GetString();
     if(string.IsNullOrWhiteSpace(queueId))throw new JsonException("桌面队列未返回消息回执。");
     if(start.Version!=_versions.GetValueOrDefault(threadId))
     {
      stage="核对桌面队列";
      var pending=false;
      string? cursor=null;
      do
      {
       var page=await client.RequestAsync("thread/queue/list",new{threadId,cursor,limit=100},request.Token);
       pending=page.GetProperty("data").EnumerateArray().Any(item=>item.GetProperty("id").GetString()==queueId);
       cursor=page.TryGetProperty("nextCursor",out var next)&&next.ValueKind==JsonValueKind.String?next.GetString():null;
      }while(!pending&&cursor is not null);
      if(!pending){_starting.Remove(threadId);continue;}
     }
     stage="唤醒桌面对话";
     // 入队回执保留到唤醒成功；唤醒失败时只重试唤醒，不能再次提交消息。
     wakeQueuedThread!(threadId);
    }
    _starting.Remove(threadId);
    // 旧轮次的迟到回执不能替代本次续作；尚未消费的队列消息可直接用于本次唤醒。
    if(!start.Queued&&start.Version!=_versions.GetValueOrDefault(threadId))continue;
    _handled.Add(threadId);
    LastDeliveryMessage=start.Queued?"续作指令已加入桌面队列，已请求唤醒原对话。":"已发送续作指令。";
    return true;
   }
  }
  catch(AppServerRpcException error)
  {
   // 后台明确拒绝的请求可以重试；结果未知的请求保留，不能盲目重发。
   if(stage!="核对桌面队列")_starting.Remove(threadId);
   LastError=$"{stage}失败：{error.Message}";
   return false;
  }
  catch(OperationCanceledException)
  {
   LastError=_starting.ContainsKey(threadId)?"等待发送结果超时，保留原请求继续核对":"恢复对话超时或已取消";
   return false;
  }
  catch(Exception error)
  {
   LastError=stage=="唤醒桌面对话"?$"指令已加入桌面队列，唤醒失败，下次只重试唤醒：{error.Message}"
    :_starting.ContainsKey(threadId)?$"发送结果未知，请在 Codex 中核对：{error.Message}":$"{stage}失败：{error.Message}";
   return false;
  }
 }
 static bool QueueUnsupported(AppServerRpcException error)=>error.Code==-32601||error.Code==-32600&&
  error.Message.StartsWith("Invalid request: unknown variant `thread/queue/add`",StringComparison.Ordinal);

 static async Task ReleaseDirectThreadAsync(AppServerClient client,string threadId,Task<JsonElement> resume,Task<JsonElement>? submission,TurnCompletion? completion)
 {
  using var notifications=completion;
  try{await resume.ConfigureAwait(false);}
  catch{return;} // 恢复未成功，当前连接没有取得写入权。

  try
  {
   if(submission is null)return;
   var accepted=await submission.ConfigureAwait(false);
   var turnId=accepted.GetProperty("turn").GetProperty("id").GetString()!;
   var finished=notifications!.ForTurn(turnId);
   var sawActive=false;
   // 先等本轮的完成通知。回执之后的首次空闲可能仍处于启动间隙。
   while(client.IsConnected&&!finished.IsCompleted)
   {
    var result=await RequestWhileConnectedAsync(client,"thread/read",new{threadId,includeTurns=false},finished).ConfigureAwait(false);
    if(result is null)return;
    var state=ThreadStatus(result.Value);
    if(sawActive&&(state is "idle" or "notLoaded" or "systemError"))return;
    if(state=="active")sawActive=true;
    await Task.WhenAny(finished,Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
   }
  }
  catch(AppServerRpcException) { } // 被拒绝的提交也需要释放已恢复的会话。
  catch(WebSocketException) { } // 连接关闭时，后台会移除该连接的订阅。
  finally
  {
   await RequestWhileConnectedAsync(client,"thread/unsubscribe",new{threadId}).ConfigureAwait(false);
  }
 }

 static string? ThreadStatus(JsonElement result)=>
  result.ValueKind==JsonValueKind.Object&&result.TryGetProperty("thread",out var thread)&&
  thread.ValueKind==JsonValueKind.Object&&thread.TryGetProperty("status",out var status)&&
  status.ValueKind==JsonValueKind.Object&&status.TryGetProperty("type",out var type)&&
  type.ValueKind==JsonValueKind.String?type.GetString():null;

 static async Task<JsonElement?> RequestWhileConnectedAsync(AppServerClient client,string method,object parameters,Task? finished=null)
 {
  while(client.IsConnected&&finished?.IsCompleted!=true)
  {
   using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
   try{return await client.RequestAsync(method,parameters,timeout.Token).ConfigureAwait(false);}
   catch(Exception error) when(error is AppServerRpcException or OperationCanceledException or WebSocketException or ObjectDisposedException)
   {
    if(client.IsConnected)await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
   }
  }
  return null;
 }

 sealed class TurnCompletion : IDisposable
 {
  readonly AppServerClient _client;
  readonly string _threadId;
  readonly ConcurrentDictionary<string,TaskCompletionSource> _turns=new();

  public TurnCompletion(AppServerClient client,string threadId)
  {
   _client=client;
   _threadId=threadId;
   _client.TurnCompleted+=OnCompleted;
  }

  public Task ForTurn(string turnId)=>Signal(turnId).Task;
  TaskCompletionSource Signal(string turnId)=>_turns.GetOrAdd(turnId,static _=>new(TaskCreationOptions.RunContinuationsAsynchronously));
  void OnCompleted(string threadId,string turnId)
  {
   if(threadId==_threadId)Signal(turnId).TrySetResult();
  }
  public void Dispose()=>_client.TurnCompleted-=OnCompleted;
 }
}

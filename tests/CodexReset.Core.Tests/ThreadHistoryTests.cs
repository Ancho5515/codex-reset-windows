using CodexReset.Core;
using Microsoft.Data.Sqlite;
namespace CodexReset.Core.Tests;
public class ThreadHistoryTests {
 [Fact] public void OnlyLatestQuotaFailureIsEligibleForContinuation() {
  var home=Path.Combine(Path.GetTempPath(),"codex-reset-paused-"+Guid.NewGuid().ToString("N"));
  Directory.CreateDirectory(home);
  try {
   using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(home,"state_5.sqlite"),Pooling=false}.ToString())) {
    db.Open();using var command=db.CreateCommand();command.CommandText="""
     CREATE TABLE threads (id TEXT PRIMARY KEY,title TEXT,cwd TEXT,updated_at INTEGER,archived INTEGER,source TEXT);
     INSERT INTO threads VALUES ('waiting','等待恢复的对话','D:\\Test',100,0,'cli'),('finished','已经完成的对话','D:\\Test',100,0,'cli'),('running','正在运行的对话','D:\\Test',100,0,'cli'),('stopped','用户停止的对话','D:\\Test',100,0,'cli'),('archived','已归档的对话','D:\\Test',100,1,'cli'),('child','子代理对话','D:\\Test',100,0,'{"subagent":{}}');
     """;command.ExecuteNonQuery();
   }
   using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(home,"thread_history_1.sqlite"),Pooling=false}.ToString())) {
    db.Open();using var command=db.CreateCommand();command.CommandText="""
     CREATE TABLE thread_turns (thread_id TEXT,turn_id TEXT,rollout_ordinal INTEGER,status TEXT,error_json TEXT,started_at INTEGER);
     CREATE TABLE thread_items (thread_id TEXT,item_type TEXT,item_json TEXT,rollout_ordinal INTEGER);
     INSERT INTO thread_turns VALUES
       ('waiting','z-old',1,'failed','{"codexErrorInfo":"usageLimitExceeded"}',100),
       ('waiting','a-current',2,'failed','{"codexErrorInfo":"usageLimitExceeded"}',101),
       ('finished','old',1,'failed','{"codexErrorInfo":"usageLimitExceeded"}',100),
       ('finished','new',2,'completed',NULL,101),
       ('running','old',1,'failed','{"codexErrorInfo":"usageLimitExceeded"}',100),
       ('running','new',2,'inProgress',NULL,101),
       ('stopped','old',1,'failed','{"codexErrorInfo":"usageLimitExceeded"}',100),
       ('stopped','new',2,'interrupted',NULL,101),
       ('archived','old',1,'failed','{"codexErrorInfo":"usageLimitExceeded"}',100),
       ('child','old',1,'failed','{"codexErrorInfo":"usageLimitExceeded"}',100);
     """;command.ExecuteNonQuery();
   }
   var thread=Assert.Single(new ThreadHistory(home).PausedThreads());
   Assert.Equal("waiting",thread.ThreadId);
   Assert.Equal("a-current",thread.PausedTurnId);
   Assert.Equal(101,thread.Timestamp);
  } finally { SqliteConnection.ClearAllPools();Directory.Delete(home,true); }
 }


 [Theory]
 [InlineData("failed","usageLimitExceeded",true)]
 [InlineData("completed",null,false)]
 [InlineData("inProgress",null,false)]
 [InlineData("interrupted",null,false)]
 [InlineData("failed","other",false)]
 public void UsesCurrentRolloutBranchWithoutChangingConversationIdentity(string status,string? error,bool eligible) {
  const string id="01a21067-c1b4-7371-9a3b-77175c740f0b";
  const string branch="01a21080-0504-72b1-a73d-b432450afa67";
  var home=Path.Combine(Path.GetTempPath(),"codex-reset-branch-"+Guid.NewGuid().ToString("N"));
  Directory.CreateDirectory(home);
  try {
   using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(home,"state_5.sqlite"),Pooling=false}.ToString())) {
    db.Open();using var command=db.CreateCommand();command.CommandText=$"""
     CREATE TABLE threads (id TEXT PRIMARY KEY,title TEXT,cwd TEXT,updated_at INTEGER,archived INTEGER,source TEXT,rollout_path TEXT);
     INSERT INTO threads VALUES ('{id}','当前对话','D:\\Test',200,0,'vscode','C:\\sessions\\rollout-2026-11-25T10-19-15-{id}_{branch}.jsonl');
     """;command.ExecuteNonQuery();
   }
   using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(home,"thread_history_1.sqlite"),Pooling=false}.ToString())) {
    db.Open();using var command=db.CreateCommand();command.CommandText=$"""
     CREATE TABLE thread_turns (thread_id TEXT,turn_id TEXT,rollout_ordinal INTEGER,status TEXT,error_json TEXT,started_at INTEGER);
     INSERT INTO thread_turns VALUES ('{id}','old-turn',900,'{(eligible?"interrupted":"failed")}',$oldError,100);
     INSERT INTO thread_turns VALUES ('{branch}','current-turn',1,$status,$error,200);
     """;
    command.Parameters.AddWithValue("$status",status);
    command.Parameters.AddWithValue("$oldError","{\"codexErrorInfo\":\"usageLimitExceeded\"}");
    command.Parameters.AddWithValue("$error",error is null?DBNull.Value:$"{{\"codexErrorInfo\":\"{error}\"}}");
    command.ExecuteNonQuery();
   }
   var history=new ThreadHistory(home);
   Assert.Equal(id,Assert.Single(history.AllThreads()).ThreadId);
   var paused=history.PausedThreads();
   if(!eligible) { Assert.Empty(paused);return; }
   var thread=Assert.Single(paused);
   Assert.Equal(id,thread.ThreadId);
   Assert.Equal("current-turn",thread.PausedTurnId);
   Assert.Equal(200,thread.Timestamp);
  } finally { SqliteConnection.ClearAllPools();Directory.Delete(home,true); }
 }

 [Fact] public void UsesDesktopNameAndConversationActivityTime() {
  var threads=ReadThreads("""
     CREATE TABLE threads (id TEXT PRIMARY KEY, title TEXT, name TEXT, cwd TEXT, updated_at INTEGER, updated_at_ms INTEGER, recency_at INTEGER, archived INTEGER, source TEXT);
     INSERT INTO threads VALUES ('older','第一句提示词','保存的对话标题','D:\Projects\Calibration',200,200000,100,0,'cli');
     INSERT INTO threads VALUES ('newer','另一个长提示词','新的对话标题','D:\Projects\Calibration',150,150000,120,0,'cli');
     INSERT INTO threads VALUES ('unnamed','不应当作标题的提示词',NULL,'D:\Projects\Notes',80,80000,0,0,'cli');
     """);
  Assert.Equal(new[]{"newer","older","unnamed"},threads.Select(x=>x.ThreadId));
  Assert.Equal("保存的对话标题",threads[1].Title);
  Assert.Equal(100,threads[1].Timestamp);
  Assert.Equal("未命名对话",threads[2].Title);
  Assert.Equal(80,threads[2].Timestamp);
 }

 [Fact] public void ResolvesSavedProjectNamesAndDirectoryNames() {
  var threads=ReadThreads("""
   CREATE TABLE threads (id TEXT PRIMARY KEY, title TEXT, name TEXT, cwd TEXT, updated_at INTEGER, recency_at INTEGER, project_id TEXT, archived INTEGER, source TEXT);
   CREATE TABLE projects (id TEXT PRIMARY KEY,name TEXT);
   CREATE TABLE project_roots (project_id TEXT,path TEXT);
   INSERT INTO projects VALUES ('calibration','LED 校准'),('tools','校准工具');
   INSERT INTO project_roots VALUES ('calibration','D:\Projects\Calibration'),('tools','D:\Projects\Calibration\tools');
   INSERT INTO threads VALUES ('root','提示词','根目录任务','\\?\D:\Projects\Calibration\',100,100,NULL,0,'cli');
   INSERT INTO threads VALUES ('child','提示词','子目录任务','d:/projects/calibration/tools/src',100,100,NULL,0,'cli');
   INSERT INTO threads VALUES ('assigned','提示词','已关联任务','D:\Other','100',100,'tools',0,'cli');
   INSERT INTO threads VALUES ('outside','提示词','其他任务','D:\Projects\CalibrationOther',100,100,NULL,0,'cli');
   INSERT INTO threads VALUES ('none','提示词','独立任务','',100,100,NULL,0,'cli');
   """).ToDictionary(x=>x.ThreadId);
  Assert.Equal("LED 校准",threads["root"].ProjectName);
  Assert.Equal("校准工具",threads["child"].ProjectName);
  Assert.Equal("校准工具",threads["assigned"].ProjectName);
  Assert.Equal("CalibrationOther",threads["outside"].ProjectName);
  Assert.Equal("未关联项目",threads["none"].ProjectName);
 }

 [Fact] public void ReadsDatabaseWithoutDesktopMetadata() {
  var thread=Assert.Single(ReadThreads("""
   CREATE TABLE threads (id TEXT PRIMARY KEY,title TEXT,cwd TEXT,updated_at INTEGER,archived INTEGER,source TEXT);
   INSERT INTO threads VALUES ('legacy','已有标题','D:\Projects\Legacy',100,0,'cli');
   """));
  Assert.Equal("已有标题",thread.Title);
  Assert.Equal("Legacy",thread.ProjectName);
  Assert.Equal(100,thread.Timestamp);
 }

 static IReadOnlyList<CodexThread> ReadThreads(string sql) {
  var home=Path.Combine(Path.GetTempPath(),"codex-reset-metadata-"+Guid.NewGuid().ToString("N"));
  Directory.CreateDirectory(home);
  try {
   using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(home,"state_5.sqlite"),Pooling=false}.ToString())) {
    db.Open();using var command=db.CreateCommand();command.CommandText=sql;command.ExecuteNonQuery();
   }
   return new ThreadHistory(home).AllThreads();
  } finally { SqliteConnection.ClearAllPools();Directory.Delete(home,true); }
 }
}

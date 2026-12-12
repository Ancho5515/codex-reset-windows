using System.Diagnostics;
using System.Runtime.InteropServices;
namespace CodexReset.Core;
public static class WindowsGuiFallback {
 public static Action<string>? GetQueuedThreadWaker()
 {
  if(!OperatingSystem.IsWindows())return null;
  const uint appId=21;
  const uint command=1;
  return HasCodexAssociation(appId)||HasCodexAssociation(command)?WakeQueuedThread:null;
 }
 static bool HasCodexAssociation(uint property)
 {
  const uint isProtocol=0x1000;
  uint length=0;
  // S_FALSE 表示已找到协议关联，空缓冲区只查询所需长度。
  return AssocQueryString(isProtocol,property,"codex","open",IntPtr.Zero,ref length)==1&&length>1;
 }
 [DllImport("shlwapi.dll",EntryPoint="AssocQueryStringW",CharSet=CharSet.Unicode,ExactSpelling=true)]
 static extern int AssocQueryString(uint flags,uint property,string protocol,string verb,IntPtr value,ref uint length);
 public static void WakeQueuedThread(string threadId)=>Process.Start(new ProcessStartInfo($"codex://threads/wake/{Uri.EscapeDataString(threadId)}"){UseShellExecute=true});
 [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
 public static async Task<bool> OpenThreadAsync(string threadId,CancellationToken ct=default){
  try{Process.Start(new ProcessStartInfo($"codex://threads/{Uri.EscapeDataString(threadId)}"){UseShellExecute=true});await Task.Delay(2500,ct);var p=Process.GetProcesses().FirstOrDefault(x=>x.ProcessName.Contains("Codex",StringComparison.OrdinalIgnoreCase)||x.ProcessName.Contains("ChatGPT",StringComparison.OrdinalIgnoreCase));return p is not null&&p.MainWindowHandle!=IntPtr.Zero&&SetForegroundWindow(p.MainWindowHandle);}catch{return false;}
 }
}

using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Windows;

namespace CodexMulti;

public partial class App : Application
{
    private Mutex? singleton;
    private string Pipe => "CodexMulti-" + WindowsIdentity.GetCurrent().User!.Value;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            if (e.Args.Length > 0 && e.Args[0] == "--self-test") { var result = await SelfTests.Run(); Store.AtomicWrite(e.Args.Length > 1 ? e.Args[1] : Path.Combine(Store.PhysicalLocal, "CodexMulti/self-test.txt"), result); Shutdown(result.Contains("FAIL") ? 1 : 0); return; }
            if (e.Args.Length > 0 && e.Args[0] == "--rollback") { Integration.Rollback(); Shutdown(); return; }
            var smoke = e.Args.Length > 0 && e.Args[0] == "--ui-smoke";
            if (!smoke)
            {
                singleton = new Mutex(true, "Local\\" + Pipe, out var first);
                if (!first)
                {
                    using var client = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                    await client.ConnectAsync(10000); using var writer = new StreamWriter(client,Encoding.UTF8,1024,true) {AutoFlush=true}; await writer.WriteLineAsync(JsonSerializer.Serialize(e.Args));
                    if(e.Args.Length>0 && e.Args[0]=="--exit") {Shutdown();return;}
                    using var response=new StreamReader(client,Encoding.UTF8,false,1024,true);var ack=await response.ReadLineAsync();
                    if(ack!=null && ack.StartsWith("error:"))throw new InvalidOperationException(ack[6..]);Shutdown(); return;
                }
            }
            if (!smoke)
            {
                try { Integration.RegisterProtocol(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); }
            }
            var store = new Store(); store.Load(); var main = new MainWindow(store, smoke); MainWindow = main;
            if (!smoke) _ = Listen(main);
            main.Show();
            if (smoke) { await Task.Delay(1500); main.Capture(e.Args[1]); main.ExitManager(); return; }
            if (e.Args.Length == 2 && e.Args[0] is "--updated" or "--update-failed")
            {
                await ManagerUpdate.Acknowledge(main, store, e.Args);
                return;
            }
            await main.HandleArguments(e.Args);
        }
        catch (Exception ex)
        {
            try { Store.AtomicWrite(Path.Combine(Store.PhysicalLocal,"CodexMulti/startup-error.log"),Secrets.Redact(ex.ToString())); } catch {}
            if (e.Args.Length == 0 || e.Args[0] != "--updated")
                MessageBox.Show(Secrets.Redact(ex.Message), "Codex 多开管理器", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
    private async Task Listen(MainWindow main)
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(); using var reader = new StreamReader(pipe,Encoding.UTF8,false,1024,true); var line = await reader.ReadLineAsync();
                var args = JsonSerializer.Deserialize<string[]>(line ?? "[]") ?? Array.Empty<string>();
                string ack="ok";
                try { await(await Dispatcher.InvokeAsync(()=>main.HandleArguments(args))); }
                catch(Exception ex) { ack="error:"+Secrets.Redact(ex.Message);Store.AtomicWrite(Path.Combine(Store.PhysicalLocal,"CodexMulti/command-error.log"),Secrets.Redact(ex.ToString())); }
                using var writer=new StreamWriter(pipe,Encoding.UTF8,1024,true){AutoFlush=true};await writer.WriteLineAsync(ack);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.GetType().Name); await Task.Delay(1000); }
        }
    }
    protected override void OnExit(ExitEventArgs e) { singleton?.Dispose(); base.OnExit(e); }
}

param([Parameter(Mandatory=$true)][string]$EmployeeDirectory)
$ErrorActionPreference='Stop'
$employeePath=(Resolve-Path -LiteralPath $EmployeeDirectory).Path
$probeRoot=Join-Path ([IO.Path]::GetTempPath()) ('ChatGptBridge-EmployeeStartupProbe-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeRoot | Out-Null
$assemblyReferences=(Get-ChildItem -LiteralPath $employeePath -Filter 'ChatGptBridge*.dll' | ForEach-Object {
  '<Reference Include="'+[System.Security.SecurityElement]::Escape($_.BaseName)+'"><HintPath>'+
  [System.Security.SecurityElement]::Escape($_.FullName)+'</HintPath></Reference>'
}) -join "`r`n"
$project=@"
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF><UseWindowsForms>true</UseWindowsForms><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
<ItemGroup>$assemblyReferences</ItemGroup>
</Project>
"@
Set-Content -LiteralPath (Join-Path $probeRoot 'DesktopStartupProbe.csproj') -Value $project -Encoding utf8
$program=@'
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows;
using System.Windows.Threading;
using ChatGptBridge.LocalDesktop;
using ChatGptBridge.LocalShared;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving+=(context,name)=>{
            var path=Path.Combine(args[0],name.Name+".dll");
            return File.Exists(path)?context.LoadFromAssemblyPath(path):null;
        };
        var app=new System.Windows.Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var fixtureRoot=Path.Combine(Path.GetTempPath(),"ChatGptBridge-desktop-startup-probe",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            CheckCase(["chatgptbridge://activate?invalid"],true,Path.Combine(fixtureRoot,"invalid-link"));
            CheckCase([],false,Path.Combine(fixtureRoot,"pending"));
            Console.WriteLine("PASS: invalid activation preserves enrolled runtime; pending enrollment never starts runtime. No live credentials or writes used.");
            return 0;
        }
        catch(Exception error){Console.Error.WriteLine(error.GetType().Name+": "+error.Message);return 1;}
        finally{app.Shutdown();}
    }
    private static void CheckCase(string[] args,bool enrolled,string directory)
    {
        // Constructor only reads the existing store. Before its queued startup executes,
        // replace every state/store/directory dependency with this isolated fixture.
        var window=new MainWindow(args);
        var state=new LocalState {
            Profile=new("https://127.0.0.1:64993","",""),
            Credential=new(Guid.NewGuid().ToString("N"),SecretValues.NewSecret()),
            Enrolled=enrolled,
            PendingEnrollment=enrolled?null:new(1,new("https://127.0.0.1:64993","",""),SecretValues.NewSecret(),DateTimeOffset.UtcNow.AddHours(1),"startup-probe"),
            Catalog=new LocalState().Catalog with{Paused=true}
        };
        Set(window,"directory",directory);
        Set(window,"store",new ProtectedStore<LocalState>(directory,"settings.dpapi"));
        Set(window,"state",state);
        try
        {
            var frame=new DispatcherFrame();
            window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
            var runtime=Get(window,"runtime");
            if(enrolled&&runtime is null)throw new InvalidOperationException("Registered cold start with invalid activation failed to start the existing runtime.");
            if(!enrolled&&runtime is not null)throw new InvalidOperationException("Unenrolled pending state started a runtime.");
            if(!ReferenceEquals(Get(window,"state"),state))throw new InvalidOperationException("Startup unexpectedly replaced the fixture state.");
        }
        finally
        {
            var stopped=(Task)typeof(MainWindow).GetMethod("StopRuntimeAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,null)!;
            if(!stopped.IsCompleted)
            {
                var cleanupFrame=new DispatcherFrame();
                _=stopped.ContinueWith(_=>window.Dispatcher.BeginInvoke(new Action(()=>cleanupFrame.Continue=false)));
                Dispatcher.PushFrame(cleanupFrame);
            }
            stopped.GetAwaiter().GetResult();
            ((System.Windows.Forms.NotifyIcon)Get(window,"tray")!).Dispose();
            ((DeviceApi)Get(window,"api")!).Dispose();Set(window,"exiting",true);window.Close();
        }
    }
    private static object? Get(object target,string name)=>target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target,string name,object value)=>target.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(target,value);
}
'@
Set-Content -LiteralPath (Join-Path $probeRoot 'Program.cs') -Value $program -Encoding utf8
& dotnet run --project (Join-Path $probeRoot 'DesktopStartupProbe.csproj') -- $employeePath
exit $LASTEXITCODE

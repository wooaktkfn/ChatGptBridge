using System.Security.Principal;
using ChatGptBridge.LocalShared;
using W=System.Windows;

namespace ChatGptBridge.LocalDesktop;

public partial class App : W.Application
{
    private Mutex? instance;
    private readonly CancellationTokenSource stopDispatch=new();
    protected override async void OnStartup(W.StartupEventArgs e)
    {
        base.OnStartup(e);
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,22000)||!Environment.Is64BitProcess)
        {W.MessageBox.Show("Windows 11 x64에서 실행하세요.");Shutdown(1);return;}
        instance=new Mutex(false,@"Local\ChatGptBridgeLocal-"+WindowsIdentity.GetCurrent().User!.Value);
        var pipeName="ChatGptBridgeLocal-"+WindowsIdentity.GetCurrent().User!.Value+"-"+System.Diagnostics.Process.GetCurrentProcess().SessionId;
        bool owns;
        try{owns=instance.WaitOne(0);}catch(AbandonedMutexException){owns=true;}
        if(!owns)
        {
            if(e.Args.Contains("--open",StringComparer.Ordinal))
            {
                try {await ActivationDispatch.SendAsync(pipeName,"open");}
                catch(Exception){W.MessageBox.Show("실행 중인 프로그램에 활성화 링크를 전달하지 못했습니다. 트레이에서 열고 ‘직원 활성화 링크 입력’을 사용하세요.");}
            }
            else W.MessageBox.Show("ChatGptBridge Local이 이미 실행 중입니다. 작업 표시줄의 트레이 아이콘을 여세요.");
            Shutdown();return;
        }
        try
        {
            var window=new MainWindow(e.Args);MainWindow=window;
            if(!e.Args.Contains("--tray",StringComparer.Ordinal))window.Show();
            _=ReceiveActivationsAsync(pipeName,window);
        }
        catch(Exception error)
        {
            W.MessageBox.Show($"보호된 설정을 열 수 없습니다 ({error.GetType().Name}). 기존 설정을 삭제하지 말고 관리자에게 문의하세요.");
            Shutdown(1);
        }
    }
    private async Task ReceiveActivationsAsync(string pipeName,MainWindow window)
    {
        try {await ActivationDispatch.ReceiveAsync(pipeName,value=>Dispatcher.InvokeAsync(()=>
        {
            if(value=="open")window.ShowFromProtocol();
        }).Task,stopDispatch.Token);}
        catch(Exception) {if(!stopDispatch.IsCancellationRequested)Dispatcher.Invoke(()=>W.MessageBox.Show("활성화 링크 자동 열기를 시작할 수 없습니다. ‘직원 활성화 링크 입력’을 사용하세요."));}
    }
    protected override void OnExit(W.ExitEventArgs e){stopDispatch.Cancel();instance?.Dispose();stopDispatch.Dispose();base.OnExit(e);}
}

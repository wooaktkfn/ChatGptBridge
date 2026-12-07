using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ChatGptBridge.Client;
using ChatGptBridge.LocalShared;
using C=System.Windows.Controls;
using W=System.Windows;
using F=System.Windows.Forms;

namespace ChatGptBridge.LocalDesktop;

public sealed class MainWindow : W.Window
{
    private readonly string directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ChatGptBridgeLocal");
    private readonly ProtectedStore<LocalState> store;
    private readonly DeviceApi api=new();
    private readonly SemaphoreSlim actions=new(1,1);
    private readonly C.StackPanel panel=new(){Margin=new W.Thickness(20)};
    private readonly C.TextBlock status=new(){Text="PC 등록 필요",Margin=new W.Thickness(0,0,0,10),TextWrapping=W.TextWrapping.Wrap};
    private readonly C.TextBlock company=new(){TextWrapping=W.TextWrapping.Wrap,Margin=new W.Thickness(0,0,0,12)};
    private readonly C.ListBox projects=new(){MinHeight=180,MaxHeight=270};
    private readonly C.CheckBox writes=new(){Content="선택한 프로젝트의 파일 수정 허용",Margin=new W.Thickness(0,12,0,8)};
    private readonly C.CheckBox startup=new(){Content="Windows 로그인 시 자동 시작",Margin=new W.Thickness(0,8,0,12)};
    private LocalState state;
    private LocalAgentRuntime? runtime;
    private ProjectCatalogService? catalogService;
    private Task? runtimeTask;
    private readonly F.NotifyIcon tray;
    private bool rendering,exiting;
    private RegisteredProject? Selected=>projects.SelectedItem as RegisteredProject;

    public MainWindow(string[] args)
    {
        Title=$"ChatGptBridge {LocalVersion.Value}";Width=790;Height=750;MinWidth=660;MinHeight=630;
        store=new(directory,"settings.dpapi");state=store.Load()??new LocalState();
        Content=new C.ScrollViewer{Content=panel,VerticalScrollBarVisibility=C.ScrollBarVisibility.Auto};
        panel.Children.Add(new C.TextBlock{Text="ChatGptBridge Local",FontSize=23,FontWeight=W.FontWeights.Bold,Margin=new W.Thickness(0,0,0,12)});
        panel.Children.Add(status);panel.Children.Add(company);
        var enrollmentBar=new C.WrapPanel();
        AddButton(enrollmentBar,"직원 활성화 링크 입력",PasteActivationAsync);
        AddButton(enrollmentBar,"기존 등록파일 (호환)",ImportAsync);
        AddButton(enrollmentBar,"연결 재시도",RetryEnrollmentAsync);
        AddButton(enrollmentBar,"ChatGPT 연결 코드",PairAsync);
        AddButton(enrollmentBar,"ChatGPT 연결 해제",UnlinkAsync);
        panel.Children.Add(enrollmentBar);
        var setupBar=new C.WrapPanel();
        AddButton(setupBar,"회사 MCP 주소 복사",CopyMcpAsync);
        AddButton(setupBar,"ChatGPT 등록 안내",ChatGptSetupAsync);
        panel.Children.Add(setupBar);
        panel.Children.Add(new C.TextBlock{Text="등록 프로젝트 — 클릭하여 경로·수정 허용 확인",Margin=new W.Thickness(0,14,0,8)});
        projects.DisplayMemberPath="Name";projects.SelectionChanged+=(_,_)=>RenderSelection();
        panel.Children.Add(projects);
        var projectBar=new C.WrapPanel();
        AddButton(projectBar,"＋ 프로젝트 추가",AddProjectAsync);
        AddButton(projectBar,"이름 변경",RenameAsync);
        AddButton(projectBar,"등록 해제",RemoveAsync);
        AddButton(projectBar,"일시 중지 / 재개",PauseAsync);
        panel.Children.Add(projectBar);
        panel.Children.Add(writes);
        writes.Click+=async (_,_)=>await Act(async ()=>{
            if(Selected is null)return;
            await UpdateCatalogAsync(state.Catalog.WithProjectWrites(Selected.WorkspaceId,writes.IsChecked==true));
        });
        panel.Children.Add(startup);
        startup.Click+=async (_,_)=>await Act(async ()=>{
            var enabled=startup.IsChecked==true;StartupRegistration.SetEnabled(enabled);
            state=state with{Catalog=state.Catalog with{StartAtLogin=enabled}};store.Save(state);await Task.CompletedTask;
        });
        panel.Children.Add(new C.TextBlock {Text="읽기/수정은 이 PC에서 실행됩니다. 파일 내용은 Router와 OpenAI를 거칩니다.\n"
            +"닫기(X)는 트레이로 숨깁니다. 완전 종료는 트레이 메뉴를 사용하세요.\n"
            +"처음 사용: 직원 활성화 링크 → 프로젝트 추가 → 본인 ChatGPT에 회사 MCP 주소 등록 → 연결 코드 승인.\n"
            +"활성화 링크·연결코드·비밀값을 ChatGPT 대화에 붙이지 마세요.",TextWrapping=W.TextWrapping.Wrap});
        tray=new F.NotifyIcon {Text="ChatGptBridge Local",Visible=true,Icon=System.Drawing.SystemIcons.Application};
        var menu=new F.ContextMenuStrip();menu.Items.Add("열기",null,(_,_)=>Dispatcher.Invoke(()=>{Show();Activate();}));
        menu.Items.Add("종료",null,async (_,_)=>await ExitAsync());tray.ContextMenuStrip=menu;
        tray.DoubleClick+=(_,_)=>{Show();Activate();};
        Closing+=OnClosing;
        Render();
        Dispatcher.BeginInvoke(new Action(async ()=>{
            await Act(async ()=>{
                try
                {
                    var imported=args.FirstOrDefault(a=>a.EndsWith(".cgb",StringComparison.OrdinalIgnoreCase));
                    if(imported is not null&&!state.Enrolled)await LoadEnrollmentAsync(imported);
                }
                finally
                {
                    // A cancelled or invalid activation must not prevent an existing PC connection from starting.
                    if(state.Enrolled&&runtime is null)await StartRuntimeAsync();
                }
            });
        }));
    }
    private void AddButton(C.Panel parent,string text,Func<Task> action)
    {
        var b=new C.Button{Content=text,Padding=new W.Thickness(10,6,10,6),Margin=new W.Thickness(0,0,8,7)};
        b.Click+=async (_,_)=>await Act(action);parent.Children.Add(b);
    }
    internal void ShowFromProtocol()
    {
        Show();if(WindowState==W.WindowState.Minimized)WindowState=W.WindowState.Normal;Activate();
    }
    private async Task Act(Func<Task> action,bool wait=false)
    {
        if(wait)await actions.WaitAsync();else if(!await actions.WaitAsync(0))return;
        panel.IsEnabled=false;
        try{await action();}
        catch(Exception error)
        {
            status.Text=error is ArgumentException or InvalidOperationException?error.Message:
                $"작업을 완료하지 못했습니다 ({error.GetType().Name}). Router·네트워크·등록 상태를 확인하세요.";
        }
        finally{panel.IsEnabled=true;actions.Release();Render();}
    }
    private void Render()
    {
        rendering=true;
        var old=Selected?.WorkspaceId??state.Catalog.SelectedWorkspaceId;
        projects.ItemsSource=state.Catalog.GetProjects();
        projects.SelectedItem=state.Catalog.GetProjects().FirstOrDefault(p=>p.WorkspaceId==old)??state.Catalog.GetProjects().FirstOrDefault();
        startup.IsChecked=state.Catalog.StartAtLogin;
        rendering=false;RenderSelection();
    }
    private void RenderSelection()
    {
        if(rendering)return;
        writes.IsEnabled=Selected is not null;writes.IsChecked=Selected?.WritesEnabled??false;
        company.Text=(state.Enrolled?"PC 등록 완료":"PC 미등록")+
            "\n회사 연결 주소: "+(state.Profile?.RouterBaseUrl??"관리자에게 받은 활성화 링크로 설정")+
            "\n폴더: "+(Selected?.ProjectRoot??"프로젝트를 추가하세요.");
    }
    private async Task ImportAsync()
    {
        var picker=new Microsoft.Win32.OpenFileDialog{Filter="ChatGptBridge 직원 등록파일|*.cgb",CheckFileExists=true};
        if(picker.ShowDialog(this)==true)await LoadEnrollmentAsync(picker.FileName);
    }
    private async Task LoadEnrollmentAsync(string path)
    {
        var file=new FileInfo(path);
        if(file.Length>32768)throw new ArgumentException("등록파일 크기 제한은 32 KiB입니다.");
        var registration=JsonSerializer.Deserialize<EnrollmentFile>(await File.ReadAllTextAsync(path),LocalJson.Options)
            ??throw new ArgumentException("직원 등록파일을 확인하세요.");
        await ApplyEnrollmentAsync(registration);
    }
    private async Task PasteActivationAsync()
    {
        var value=Ask("관리자에게 받은 본인용 활성화 링크를 붙여넣으세요","",4096);
        if(value is not null)await ApplyEnrollmentAsync(ActivationLink.Parse(value.Trim()));
    }
    private async Task ApplyEnrollmentAsync(EnrollmentFile registration)
    {
        var next=state.BeginEnrollment(registration);
        if(ReferenceEquals(next,state))
        {
            status.Text="이 링크로 이미 PC 활성화를 완료했습니다.";
            if(runtime is null)await StartRuntimeAsync();return;
        }
        if(!EnrollmentTrust.Confirm(registration))return;
        if(state.Enrolled)
        {
            if(W.MessageBox.Show(this,"기존 ChatGPT 연결을 해제하고 새 PC 등록을 진행합니다. 계속할까요?",
                "새 등록",W.MessageBoxButton.OKCancel)!=W.MessageBoxResult.OK)return;
            await api.UnlinkAsync(state);
        }
        await StopRuntimeAsync();
        state=next;
        // Save the attempted enrollment identity before sending, so a lost response can be retried safely.
        store.Save(state);await RetryEnrollmentAsync();
    }
    private async Task RetryEnrollmentAsync()
    {
        if(state.PendingEnrollment is not null)
        {
            await api.EnrollAsync(state);
            state=state with{Enrolled=true,EnrollmentInvitationHash=SecretValues.Hash(state.PendingEnrollment.Invitation),PendingEnrollment=null};store.Save(state);
        }
        await StopRuntimeAsync();await StartRuntimeAsync();
    }
    private Task CopyMcpAsync()
    {
        if(!state.Enrolled||state.Profile is null)throw new InvalidOperationException("먼저 직원 활성화 링크로 이 PC를 등록하세요.");
        W.Clipboard.SetText(RouterAddress.Endpoint(state.Profile.RouterBaseUrl,"mcp").AbsoluteUri);
        status.Text="회사 MCP 주소를 복사했습니다. 본인 ChatGPT의 Custom MCP 등록 화면에 붙여넣으세요.";
        return Task.CompletedTask;
    }
    private Task ChatGptSetupAsync()
    {
        if(!state.Enrolled||state.Profile is null)throw new InvalidOperationException("먼저 직원 활성화 링크로 이 PC를 등록하세요.");
        W.MessageBox.Show(this,"본인 ChatGPT 계정에서 플러그인 → 추가 → Add custom MCP server를 엽니다.\n"
            +"회사 MCP 주소: "+RouterAddress.Endpoint(state.Profile.RouterBaseUrl,"mcp").AbsoluteUri+"\n\n"
            +"인증은 OAuth를 선택하고, CIMD/자동 클라이언트 등록이 표시되면 선택하세요. 직원에게 Client Secret은 필요하지 않습니다.\n"
            +"앱 연결을 진행한 후 이 프로그램의 ‘ChatGPT 연결 코드’를 승인 웹페이지에 입력하세요.\n"
            +"계정에서 Custom MCP 등록 기능을 사용할 수 있어야 합니다.","개인 ChatGPT 연결",W.MessageBoxButton.OK,W.MessageBoxImage.Information);
        Process.Start(new ProcessStartInfo("https://chatgpt.com"){UseShellExecute=true});return Task.CompletedTask;
    }
    private async Task AddProjectAsync()
    {
        var picker=new Microsoft.Win32.OpenFolderDialog{Title="ChatGPT에서 접근할 로컬 NTFS 프로젝트 폴더"};
        if(picker.ShowDialog(this)!=true)return;
        var name=Ask("프로젝트 이름",Path.GetFileName(Path.TrimEndingDirectorySeparator(picker.FolderName)));
        if(name is null)return;
        await UpdateCatalogAsync(state.Catalog.WithAddedProject(picker.FolderName,name));
    }
    private async Task RenameAsync()
    {
        if(Selected is null)return;var target=Selected;var name=Ask("프로젝트 이름",target.Name);
        if(name is not null)await UpdateCatalogAsync(state.Catalog.WithRenamedProject(target.WorkspaceId,name,target.Icon));
    }
    private async Task RemoveAsync()
    {
        if(Selected is null)return;var id=Selected.WorkspaceId;
        if(W.MessageBox.Show(this,"프로젝트 연결만 제거합니다. 실제 폴더·파일은 삭제하지 않습니다.","등록 해제",
            W.MessageBoxButton.OKCancel)==W.MessageBoxResult.OK)await UpdateCatalogAsync(state.Catalog.WithoutProject(id));
    }
    private async Task PauseAsync()=>await UpdateCatalogAsync(state.Catalog with{Paused=!state.Catalog.Paused});
    private async Task UpdateCatalogAsync(ClientSettings next)
    {
        await StopRuntimeAsync();state=state with{Catalog=next};store.Save(state);await StartRuntimeAsync();
    }
    private async Task StartRuntimeAsync()
    {
        if(!state.Enrolled||state.Credential is null||state.Profile is null){status.Text="PC 등록 필요";return;}
        catalogService=new ProjectCatalogService(state.Catalog,state.Credential.DeviceId,directory);
        runtime=new LocalAgentRuntime(state,catalogService,catalogService.SetAccess);
        var current=runtime;
        current.StatusChanged+=text=>Dispatcher.BeginInvoke(new Action(()=>{if(runtime==current)status.Text=text;}));
        runtimeTask=Task.Run(()=>current.RunAsync());
        await Task.CompletedTask;
    }
    private async Task StopRuntimeAsync()
    {
        var old=runtime;runtime=null;old?.Stop();
        try{if(runtimeTask is not null)await runtimeTask;}
        finally {old?.Dispose();catalogService?.Dispose();catalogService=null;runtimeTask=null;}
    }
    private async Task PairAsync()
    {
        var code=await api.PairAsync(state);
        W.MessageBox.Show(this,"연결 코드:\n"+code.Code+"\n\n만료: "+code.ExpiresAt.ToLocalTime().ToString("HH:mm:ss")
            +"\nChatGPT 앱 연결 과정의 ChatGptBridge 승인 화면에 입력하세요.\n대화창에는 입력하지 마세요."
            +"\n새 코드가 승인되면 이전 ChatGPT 연결은 무효화됩니다.","ChatGPT 최초 연결",W.MessageBoxButton.OK,W.MessageBoxImage.Information);
    }
    private async Task UnlinkAsync()
    {
        if(W.MessageBox.Show(this,"현재 PC에 연결된 ChatGPT 권한을 해제할까요?","연결 해제",W.MessageBoxButton.OKCancel)!=W.MessageBoxResult.OK)return;
        await api.UnlinkAsync(state);status.Text="ChatGPT 연결 해제됨 — 새 연결코드로 다시 연결할 수 있습니다.";
    }
    private string? Ask(string title,string initial,int maxLength=80)
    {
        var dialog=new W.Window {Title=title,Owner=this,Width=440,Height=160,ResizeMode=W.ResizeMode.NoResize,
            WindowStartupLocation=W.WindowStartupLocation.CenterOwner};
        var contents=new C.StackPanel{Margin=new W.Thickness(16)};
        var text=new C.TextBox{Text=initial,MaxLength=maxLength,Margin=new W.Thickness(0,0,0,12)};
        var ok=new C.Button{Content="확인",IsDefault=true,Padding=new W.Thickness(8)};ok.Click+=(_,_)=>dialog.DialogResult=true;
        contents.Children.Add(text);contents.Children.Add(ok);dialog.Content=contents;
        return dialog.ShowDialog()==true?text.Text:null;
    }
    private void OnClosing(object? sender,CancelEventArgs e){if(!exiting){e.Cancel=true;Hide();}}
    private async Task ExitAsync()
    {
        await actions.WaitAsync();
        try{await StopRuntimeAsync();exiting=true;tray.Visible=false;tray.Dispose();api.Dispose();Close();W.Application.Current.Shutdown();}
        catch(Exception){W.MessageBox.Show("진행 중 작업 종료를 확인할 수 없습니다. 파일과 작업 원장을 확인하세요.");}
        finally{actions.Release();}
    }
}

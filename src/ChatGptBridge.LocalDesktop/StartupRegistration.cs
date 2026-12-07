using Microsoft.Win32;
namespace ChatGptBridge.LocalDesktop;

internal static class StartupRegistration
{
    private const string Run=@"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved=@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    public static void SetEnabled(bool enabled)
    {
        using var key=Registry.CurrentUser.CreateSubKey(Run);
        if(enabled)
        {
            key.SetValue("ChatGptBridgeLocal","\""+Environment.ProcessPath+"\" --tray",RegistryValueKind.String);
            using var approved=Registry.CurrentUser.CreateSubKey(Approved);
            approved.DeleteValue("ChatGptBridgeLocal",false);
        }
        else key.DeleteValue("ChatGptBridgeLocal",false);
    }
}

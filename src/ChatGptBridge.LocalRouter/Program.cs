using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using ChatGptBridge.LocalShared;

namespace ChatGptBridge.LocalRouter;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10,0,22000)||!Environment.Is64BitProcess) throw new PlatformNotSupportedException("Router requires Windows 11 x64.");
            var command=args.FirstOrDefault() ?? "help";
            var values=new Dictionary<string,string>(StringComparer.Ordinal);
            for(var i=1;i<args.Length;i+=2)
            {
                if(!args[i].StartsWith("--",StringComparison.Ordinal)||i+1>=args.Length||!values.TryAdd(args[i][2..],args[i+1]))
                    throw new ArgumentException("Use --name value arguments.");
            }
            string Need(string name)=>values.GetValueOrDefault(name)??throw new ArgumentException("Missing --"+name);
            var directory=Path.GetFullPath(values.GetValueOrDefault("state")??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ChatGptBridgeLocalRouter"));
            var vault=new ProtectedStore<RouterSecrets>(directory,"secrets.dpapi");
            if(command=="help")
            {
                Console.WriteLine("Commands: init --ip <private IPv4> --tunnel <tunnel_id>; init-public --ip <loopback/private IPv4> --public-url <HTTPS origin> [--port 54644]; serve; activation-link --employee <id> --out <private link.txt>; invite --employee <id> --out <file.cgb>; set-oauth --callback <exact ChatGPT callback>; show-oauth; list-devices; revoke --device <id>; unlink --device <id>. Optional: --state <private directory>.");
                return 0;
            }
            vault.EnsurePrivateDirectory();
            if(command is "init" or "init-public")
            {
                if(File.Exists(vault.FilePath)||File.Exists(Path.Combine(directory,"router.json")))
                    throw new InvalidOperationException("State already exists. Refusing to replace identity/certificates.");
                var ip=IPAddress.Parse(Need("ip"));
                var defaultPort=command=="init-public"?"54644":"54643";
                var port=int.Parse(values.GetValueOrDefault("port")??defaultPort,System.Globalization.CultureInfo.InvariantCulture);
                RouterOptions options;
                if(command=="init-public")
                {
                    options=new RouterOptions {BaseUrl=$"https://{ip}:{port}",PublicBaseUrl=RouterAddress.ValidatePublic(Need("public-url")).GetLeftPart(UriPartial.Authority)};
                }
                else
                {
                    var tunnel=Need("tunnel");
                    options=new RouterOptions { BaseUrl=$"https://{ip}:{port}",TunnelId=tunnel,
                        TunnelResource=values.GetValueOrDefault("resource")??$"https://api.openai.com/v1/mcp/{tunnel}" };
                }
                options.Validate();
                var secrets=CertificateFactory.Create(ip);
                vault.Save(secrets);options.Save(directory);
                File.WriteAllText(Path.Combine(directory,"root-ca.pem"),secrets.RootCertificatePem);
                using(var rootCertificate=X509Certificate2.CreateFromPem(secrets.RootCertificatePem))
                    File.WriteAllBytes(Path.Combine(directory,"root-ca.cer"),rootCertificate.RawData);
                Console.WriteLine($"Initialized: {directory}\nBackend: {options.BaseUrl}\nMCP: {options.McpResource}\nCA SHA256: {Fingerprint(secrets.RootCertificatePem)}\nCertificate validity: 90 days. No services started.");
                return 0;
            }
            var config=RouterOptions.Load(directory);
            var secret=vault.Load()??throw new InvalidOperationException("Run init first.");
            var registry=new SqliteRegistry(Path.Combine(directory,"routing.sqlite"));
            await registry.InitializeAsync();
            switch(command)
            {
                case "serve":
                    using(var running=new FileStream(Path.Combine(directory,"router-running.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
                        await RouterHost.RunAsync(config,secret,directory,registry);
                    break;
                case "set-oauth":
                    var callback=Need("callback");RouterOptions.ValidateCallback(callback);
                    config=config with { RedirectUris=[callback],TunnelResource=values.GetValueOrDefault("resource")??config.TunnelResource };
                    config.Save(directory);Console.WriteLine("OAuth callback saved. Restart only the LocalPilot Router.");break;
                case "show-oauth":
                    if(Console.IsOutputRedirected)throw new InvalidOperationException("Use this command in an interactive local console.");
                    Console.WriteLine("Administrator only. Do not paste this output into ChatGPT or employee packages.");
                    Console.WriteLine($"Client ID: {config.ClientId}\nClient secret: {secret.ClientSecret}\nIssuer: {config.Issuer}\nMCP resource: {config.McpResource}\nTunnel resource: {config.TunnelResource}");
                    break;
                case "invite":
                    var employee=Need("employee");
                    var expires=DateTimeOffset.UtcNow.AddHours(24);
                    var ticket=await registry.CreateInvitationAsync(employee,expires);
                    var profile=new CompanyProfile(config.BaseUrl,secret.RootCertificatePem,Fingerprint(secret.RootCertificatePem));
                    var enrollment=new EnrollmentFile(1,profile,ticket,expires,employee);
                    var target=Path.GetFullPath(Need("out"));
                    // Invitation is a credential. Require the private Router state directory.
                    if(!target.StartsWith(directory+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Invitation output must be inside the private Router state directory.");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using(var file=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        await JsonSerializer.SerializeAsync(file,enrollment,LocalJson.Options);
                    Console.WriteLine($"Created one-use enrollment file: {target}\nExpires UTC: {expires:O}\nDeliver privately to {employee}; do not reuse for other staff.");
                    break;
                case "activation-link":
                    if(string.IsNullOrEmpty(config.PublicBaseUrl))throw new InvalidOperationException("Configure a public HTTPS Router first.");
                    var linkTarget=Path.GetFullPath(Need("out"));
                    if(!string.Equals(Path.GetDirectoryName(linkTarget),directory,StringComparison.OrdinalIgnoreCase)||File.Exists(linkTarget))
                        throw new ArgumentException("Activation link output must be a new file directly inside the private Router state directory.");
                    var linkEmployee=Need("employee");
                    var linkExpires=DateTimeOffset.UtcNow.AddHours(24);
                    var linkTicket=await registry.CreateInvitationAsync(linkEmployee,linkExpires);
                    var linkEnrollment=new EnrollmentFile(1,new CompanyProfile(config.PublicBaseUrl,"",""),linkTicket,linkExpires,linkEmployee);
                    var activationUrl=ActivationLink.BuildWeb(linkEnrollment);
                    using(var linkFile=new FileStream(linkTarget,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    using(var writer=new StreamWriter(linkFile,new System.Text.UTF8Encoding(false)))
                        await writer.WriteLineAsync(activationUrl);
                    Console.WriteLine($"Created employee-specific one-use activation link: {linkTarget}\nExpires UTC: {linkExpires:O}\nDeliver the file's link privately to {linkEmployee}. No registration file is required; do not post this link in ChatGPT.");
                    break;
                case "list-devices":
                    foreach(var d in await registry.ListDevicesAsync())
                        Console.WriteLine($"{d.EmployeeId}\t{d.DeviceId}\t{d.Name}\trevoked={d.Revoked}");
                    break;
                case "revoke":
                    var revokedId=Need("device");
                    if(await registry.GetDeviceAsync(revokedId) is null)throw new ArgumentException("Device ID not found.");
                    await registry.RevokeDeviceAsync(revokedId);
                    Console.WriteLine("Device revoked. New requests are blocked; completed writes are not rolled back.");break;
                case "unlink":
                    var unlinkedId=Need("device");
                    if(await registry.GetDeviceAsync(unlinkedId) is null)throw new ArgumentException("Device ID not found.");
                    await registry.UnlinkAsync(unlinkedId);
                    Console.WriteLine("ChatGPT grants invalidated. Obtain a new PC code for reconnection.");break;
                default:throw new ArgumentException("Unknown command. Use help.");
            }
            return 0;
        }
        catch(Exception error)
        {
            // Never print exceptions that can contain request bodies, tokens or connection strings.
            Console.Error.WriteLine($"ChatGptBridge Local Router failed ({error.GetType().Name}). Check the operator guide and supplied arguments.");
            return 1;
        }
    }
    private static string Fingerprint(string pem)
    {
        using var cert=X509Certificate2.CreateFromPem(pem);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(cert.RawData));
    }
}

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using ChatGptBridge.LocalRouter;
using Xunit;

public sealed class CertificateFactoryWindowsTests
{
    [Fact]
    public async Task Windows_tls_certificate_completes_a_real_schannel_handshake()
    {
        if(!OperatingSystem.IsWindows()) return;

        var secrets=CertificateFactory.Create(IPAddress.Loopback);
        using var certificate=CertificateFactory.LoadTlsPrivate(secrets.TlsPkcs12);
        Assert.True(certificate.HasPrivateKey);

        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        try
        {
            var port=((IPEndPoint)listener.LocalEndpoint).Port;
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var server=Task.Run(async () =>
            {
                using var socket=await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream=new SslStream(socket.GetStream(),false);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate=certificate,
                    ClientCertificateRequired=false,
                    EnabledSslProtocols=SslProtocols.Tls12,
                    CertificateRevocationCheckMode=X509RevocationMode.NoCheck
                },deadline.Token);
                Assert.True(stream.IsAuthenticated);
            });

            using var client=new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback,port,deadline.Token);
            using var clientStream=new SslStream(client.GetStream(),false,(_,_,_,_)=>true);
            await clientStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost="127.0.0.1",
                EnabledSslProtocols=SslProtocols.Tls12,
                CertificateRevocationCheckMode=X509RevocationMode.NoCheck
            },deadline.Token);
            Assert.True(clientStream.IsAuthenticated);
            await server;
        }
        finally { listener.Stop(); }
    }
}

using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;

namespace ChatGptBridge.LocalShared;

public static class ActivationDispatch
{
    public static async Task SendAsync(string pipeName,string argument,CancellationToken ct=default)
    {
        ActivationLink.Parse(argument);
        var bytes=Encoding.UTF8.GetBytes(argument);
        if(bytes.Length>4096)throw new ArgumentException("활성화 링크 크기 제한은 4 KiB입니다.");
        using var client=new NamedPipeClientStream(".",pipeName,PipeDirection.Out,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(5000,ct);
        var header=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(header,bytes.Length);
        await client.WriteAsync(header,ct);await client.WriteAsync(bytes,ct);await client.FlushAsync(ct);
    }
    public static async Task ReceiveAsync(string pipeName,Func<string,Task> receive,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            using var server=new NamedPipeServerStream(pipeName,PipeDirection.In,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            try
            {
                await server.WaitForConnectionAsync(ct);
                using var readTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct);readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var header=new byte[4];await server.ReadExactlyAsync(header,readTimeout.Token);
                var length=BinaryPrimitives.ReadInt32LittleEndian(header);
                if(length is <1 or >4096)continue;
                var bytes=new byte[length];await server.ReadExactlyAsync(bytes,readTimeout.Token);
                var argument=new UTF8Encoding(false,true).GetString(bytes);ActivationLink.Parse(argument);
                await receive(argument);
            }
            catch(Exception error) when(error is IOException or ArgumentException or OperationCanceledException)
            {
                if(ct.IsCancellationRequested)return;
                // Reject incomplete or malformed local requests without exposing activation tickets.
            }
        }
    }
}

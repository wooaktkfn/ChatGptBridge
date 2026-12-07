using ChatGptBridge.LocalShared;
using Xunit;

public sealed class ActivationDispatchTests
{
    [Fact]
    public async Task Activation_link_is_forwarded_to_the_current_user_instance()
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe="ChatGptBridge-test-"+Guid.NewGuid().ToString("N");
        var value="chatgptbridge://activate?server=https%3A%2F%2Fbridge.company.test&ticket="+new string('a',64)+"&employee=test&expires=4102444800";
        var received=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener=ActivationDispatch.ReceiveAsync(pipe,message=>{received.TrySetResult(message);return Task.CompletedTask;},stop.Token);
        try
        {
            await ActivationDispatch.SendAsync(pipe,value,stop.Token);
            Assert.Equal(value,await received.Task.WaitAsync(stop.Token));
            await Assert.ThrowsAsync<ArgumentException>(()=>ActivationDispatch.SendAsync(pipe,new string('x',4097),stop.Token));
        }
        finally {stop.Cancel();await listener;}
    }
}

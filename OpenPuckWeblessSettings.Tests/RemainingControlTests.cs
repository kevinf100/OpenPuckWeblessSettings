using OpenPuckWeblessSettings.Usb;
using OpenPuckWeblessSettings.Services;

namespace OpenPuckWeblessSettings.Tests;

public sealed class RemainingControlTests
{
    [Fact]
    public void RuntimeFieldsUseCorrectOffsetsAndDoNotEnterPersistentMaps()
    {
        var bytes=NewFirmwareTests.Payload(); bytes[17]=1; bytes[18]=0xE3; bytes[19]=5; bytes[20]=1; bytes[21]=0;
        var status=OpenPuckStatusParser.ParsePuck(bytes);
        Assert.Equal((byte)1,status.RuntimeSettings[10]); Assert.Equal((byte)0xE3,status.RuntimeSettings[11]);
        Assert.Equal((byte)5,status.RuntimeSettings[12]); Assert.Equal((byte)1,status.RuntimeSettings[14]); Assert.Equal((byte)0,status.RuntimeSettings[15]);
        var fields=OpenPuckSettingsDraft.FromStatus(status).ToFieldMap(); Assert.DoesNotContain(fields.Keys,id=>id is >=10 and <=15);
    }
    [Theory]
    [InlineData(0,19,"LT")] [InlineData(1,18,"Capture / Screenshot")] [InlineData(2,16,"Touchpad Click")] [InlineData(3,17,"Mute")]
    public void NamedMappingsMatchFirmwareAndPreserveUnlistedValues(int type,byte code,string label)
    {
        Assert.Contains(MappingChoices.For(type,0)!,choice=>choice.Value==code && choice.Label==label);
        var field=ProfileFields.All.Single(field=>field.Id==40+type*9);
        Assert.Contains(ProfileFields.ChoicesFor(field,240),choice=>choice.Value==240);
        Assert.Equal("None",MappingChoices.For(type,0)![0].Label); Assert.Equal("Default (per-mode)",MappingChoices.For(type,4)![0].Label);
    }
    [Fact]
    public void FaceChordsExcludeCleanModesUnlessAlreadyAssigned()
    {
        var field=ProfileFields.All.Single(field=>field.Id==17);
        Assert.DoesNotContain(ProfileFields.ChoicesFor(field),choice=>choice.Value is 7 or 8);
        Assert.Contains(ProfileFields.ChoicesFor(field,7),choice=>choice.Value==7);
    }
    [Fact]
    public async Task CaptureDrainsMultipleBatchesAndAccumulatesPartialFrames()
    {
        var transport=new CaptureTransport(); await using var session=new OpenPuckSession(transport);
        await session.ConnectAsync(ProfileTestData.Puck,default);
        var frames=await new OpenPuckClient(session).DrainCaptureAsync(default);
        Assert.Equal(3,frames.Count); Assert.Equal(2,transport.Requests);
        Assert.Equal((byte)0,frames[^1].Payload[0]);
    }
    [Fact]
    public async Task UnsupportedCaptureReturnsTimeoutRatherThanHanging()
    {
        var transport=new CaptureTransport { Unsupported=true }; await using var session=new OpenPuckSession(transport);
        await session.ConnectAsync(ProfileTestData.Puck,default);
        await Assert.ThrowsAsync<TimeoutException>(()=>new OpenPuckClient(session).DrainCaptureAsync(default));
    }
    private sealed class CaptureTransport : IOpenPuckUsbTransport
    {
        private readonly Queue<byte[]> _replies=new(); public bool IsConnected{get;private set;} public int Requests; public bool Unsupported;
        public Task<IReadOnlyList<OpenPuckDevice>> ScanAsync(CancellationToken token)=>Task.FromResult<IReadOnlyList<OpenPuckDevice>>([ProfileTestData.Puck]);
        public Task ConnectAsync(OpenPuckDevice device,CancellationToken token){IsConnected=true;return Task.CompletedTask;}
        public Task DisconnectAsync(){IsConnected=false;return Task.CompletedTask;} public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        public Task WriteAsync(ReadOnlyMemory<byte> data,CancellationToken token)
        {
            if(data.Span[0]==1){var p=NewFirmwareTests.Payload();_replies.Enqueue([0xA5,(byte)p.Length,..p]);}
            if(data.Span[0]==6 && !Unsupported)
            {
                Requests++; if(Requests==1){_replies.Enqueue([0xA6,3,1]);_replies.Enqueue([2,3]);}
                else _replies.Enqueue([0xA6,2,1,9,0xA6,1,0]);
            }
            return Task.CompletedTask;
        }
        public Task<byte[]> ReadAsync(int max,TimeSpan timeout,CancellationToken token)=>_replies.Count==0?Task.FromException<byte[]>(new TimeoutException("Logging unavailable")):Task.FromResult(_replies.Dequeue());
    }
}

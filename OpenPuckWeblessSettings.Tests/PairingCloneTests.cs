using OpenPuckWeblessSettings.Services;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings.Tests;

public sealed class PairingCloneTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(),"opk-clone-test-"+Guid.NewGuid().ToString("N"));
    private PairingStageStore Store => new(Path.Combine(_folder,"stage.json"));
    private static string Record(byte key) => Convert.ToHexString(Enumerable.Repeat(key,24).ToArray());
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder,true); }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void ParsesBothFeatureReportShapes(bool reportId)
    {
        byte[] reply = [0xA3,24,..Convert.FromHexString(Record(7))];
        if (reportId) reply = [2,..reply];
        Assert.Equal(Record(7),OfficialPuckReader.ParseBond(reply));
        Assert.Null(OfficialPuckReader.ParseBond([0xA3,24,1]));
        Assert.Null(OfficialPuckReader.ParseBond([0xA3,24,..new byte[24]]));
        Assert.Null(OfficialPuckReader.ParseBond([3,0xA3,24,..new byte[24]]));
    }
    [Fact]
    public async Task ReaderDeduplicatesUuidPairsAndReportsInaccessibleInterfaces()
    {
        var transport = new FakeHid(); var reader = new OfficialPuckReader(transport);
        var sources = await reader.SourcesAsync(default); var source = Assert.Single(sources);
        var read = await reader.ReadAsync(source,default);
        Assert.Single(read.Records); Assert.Equal(1,read.FailedInterfaces); Assert.Equal(3,transport.Reads);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(source,canceled.Token));
    }
    [Fact]
    public async Task StageSurvivesRestartAndForgetRemovesIt()
    {
        var stage = new StagedPairings { Records = [Record(1)], PendingDestination = SelectedPuckIdentity.FromDevice(ProfileTestData.Puck) };
        await Store.SaveAsync(stage,default);
        Assert.Equal(stage.Records,(await Store.LoadAsync(default)).Records);
        Assert.Equal(stage.PendingDestination,(await Store.LoadAsync(default)).PendingDestination);
        Store.Forget(); Assert.Empty((await Store.LoadAsync(default)).Records);
        Assert.Empty(Directory.GetFiles(_folder,"*.tmp"));
    }
    [Fact]
    public async Task CopyUsesOnlyFreeSlotsKeepsExistingBondsAndVerifiesAfterCommit()
    {
        var device = new FakeClone(); device.Slots[2] = new(2,true,Record(1));
        var stage = new StagedPairings { Records = [Record(1),Record(2),Record(2),Record(3)] };
        await Store.SaveAsync(stage,default);
        var service = new PairingCloneService(device,Store);
        var preview = await service.PreviewAsync(stage,default);
        Assert.Equal(new[] {0,1},preview.Writes.Select(write => write.Slot));
        await service.CopyAsync(stage,default);
        Assert.Equal(Record(1),device.Slots[2].Record); Assert.Equal(1,device.Commits); Assert.Equal(1,device.Reconnects);
        Assert.Empty((await Store.LoadAsync(default)).Records);
    }
    [Fact]
    public async Task CapacityFailureAndInvalidRecordsDoNotWrite()
    {
        var device = new FakeClone(); for(var i=0;i<4;i++) device.Slots[i]=new(i,true,Record((byte)(i+1)));
        var service = new PairingCloneService(device,Store);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CopyAsync(new() { Records=[Record(8)] },default));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CopyAsync(new() { Records=["bad"] },default));
        Assert.Equal(0,device.Writes); Assert.Equal(0,device.Commits);
    }
    [Fact]
    public async Task FailureAfterRamWriteRetainsPendingStateAndRetryCommitsMatchingRecords()
    {
        var device = new FakeClone { FailWrite = true };
        var stage = new StagedPairings { Records=[Record(1)] }; await Store.SaveAsync(stage,default);
        var service = new PairingCloneService(device,Store);
        await Assert.ThrowsAsync<IOException>(() => service.CopyAsync(stage,default));
        var pending = await Store.LoadAsync(default); Assert.NotNull(pending.PendingDestination);
        device.FailWrite=false; await service.CopyAsync(pending,default);
        Assert.Equal(1,device.Writes); Assert.Equal(1,device.Commits); Assert.Empty((await Store.LoadAsync(default)).Records);
    }
    [Fact]
    public async Task ReconnectFailureRetainsCacheAndRejectsDifferentDestination()
    {
        var device = new FakeClone { ReconnectResult=false }; var stage = new StagedPairings { Records=[Record(1)] };
        var service = new PairingCloneService(device,Store);
        await Assert.ThrowsAsync<IOException>(() => service.CopyAsync(stage,default));
        var pending = await Store.LoadAsync(default); Assert.NotEmpty(pending.Records);
        device.Device = ProfileTestData.Puck with { SerialNumber="different" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CopyAsync(pending,default));
        Assert.Equal(1,device.Commits);
    }
    [Fact]
    public async Task ExistingPairingsWithoutPendingOperationAreNoOp()
    {
        var device = new FakeClone(); device.Slots[0]=new(0,true,Record(1));
        var stage = new StagedPairings { Records=[Record(1)] }; await Store.SaveAsync(stage,default);
        await new PairingCloneService(device,Store).CopyAsync(stage,default);
        Assert.Equal(0,device.Writes); Assert.Equal(0,device.Commits); Assert.Empty((await Store.LoadAsync(default)).Records);
    }
    [Fact]
    public async Task VerificationFailureDoesNotDiscardStagedPairings()
    {
        var device=new FakeClone { ClearOnReconnect=true }; var stage=new StagedPairings { Records=[Record(1)] };
        await Assert.ThrowsAsync<IOException>(()=>new PairingCloneService(device,Store).CopyAsync(stage,default));
        Assert.Single((await Store.LoadAsync(default)).Records);
    }
    [Fact]
    public async Task CanceledStageSavePreservesPreviousRecords()
    {
        await Store.SaveAsync(new() { Records=[Record(1)] },default);
        using var canceled=new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Store.SaveAsync(new() { Records=[Record(2)] },canceled.Token));
        Assert.Equal(Record(1),Assert.Single((await Store.LoadAsync(default)).Records));
        Assert.Empty(Directory.GetFiles(_folder,"*.tmp"));
    }

    private sealed class FakeHid : IPuckHidTransport
    {
        public int Reads;
        public Task<IReadOnlyList<PuckHidInterface>> EnumerateAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<PuckHidInterface>>(
            [new("one","serial","receiver"),new("two","serial","receiver"),new("three","serial","receiver")]);
        public Task<byte[]> ReadBondAsync(PuckHidInterface device,CancellationToken token)
        { Reads++; return device.Path=="three" ? Task.FromException<byte[]>(new IOException("Unavailable")) : Task.FromResult<byte[]>([2,0xA3,24,..Convert.FromHexString(Record(1))]); }
    }
    private sealed class FakeClone : IPairingCloneDevice
    {
        public OpenPuckDevice? Device { get; set; } = ProfileTestData.Puck;
        public OpenPuckBackupBond[] Slots = Enumerable.Range(0,4).Select(i => new OpenPuckBackupBond(i,false,new string('0',48))).ToArray();
        public int Writes,Commits,Reconnects; public bool FailWrite; public bool ReconnectResult=true; public bool ClearOnReconnect;
        public Task<IReadOnlyList<OpenPuckBackupBond>> ReadAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<OpenPuckBackupBond>>(Slots.ToArray());
        public Task WriteAsync(int slot,byte[] record,CancellationToken token)
        { Writes++; Slots[slot]=new(slot,true,Convert.ToHexString(record)); return FailWrite ? Task.FromException(new IOException("Write acknowledgement lost")) : Task.CompletedTask; }
        public Task CommitAsync(CancellationToken token) { Commits++; return Task.CompletedTask; }
        public Task<bool> ReconnectAsync(CancellationToken token) { Reconnects++; if(ClearOnReconnect) Slots=Slots.Select(slot=>slot with { Used=false }).ToArray(); return Task.FromResult(ReconnectResult); }
    }
}

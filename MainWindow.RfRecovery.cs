using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OpenPuckWeblessSettings.Usb;

namespace OpenPuckWeblessSettings;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _rfTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource? _rfCancellation;
    private RfRecoveryStatus? _rfStatus;
    private bool _rfExchanging;
    private DateTimeOffset _rfLastRefresh;
    private readonly TextBlock _rfSummary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _rfWorkflow = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _rfError = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Goldenrod };
    private readonly StackPanel _rfRows = new() { Spacing = 6 };
    private readonly Button _rfSurvey = new() { Content = "Survey ambient RF" };
    private readonly Button _rfBuilder = new() { Content = "Build RF journal" };
    private readonly List<(byte Channel, Button Hop, Button Startup)> _rfButtons = [];
    private readonly Dictionary<byte, (TextBlock Details, TextBlock Ambient, ProgressBar Noise)> _rfChannelViews = [];
    private byte? _rfPendingField;
    private DateTimeOffset _rfPendingSince;
    private ushort _rfSurveyGeneration;
    private byte _rfRequestedChannel;
    private bool _rfSawHandoff;

    private void InitializeRfPanel()
    {
        RfPanel.Children.Add(ProfileText("RF recovery & channel journal", 24));
        RfPanel.Children.Add(_rfSummary); RfPanel.Children.Add(_rfWorkflow); RfPanel.Children.Add(_rfError);
        var actions = new WrapPanel(); actions.Children.Add(_rfSurvey); actions.Children.Add(_rfBuilder); RfPanel.Children.Add(actions);
        RfPanel.Children.Add(ProfileText("Survey measures background interference. Hop waits for neutral controller input. Startup saves the channel for subsequent boots; automatic learning may replace it. Journal building tests all 14 channels and saves the winner."));
        RfPanel.Children.Add(_rfRows);
        _rfSurvey.Click += async (_, _) => await SendRfActionAsync(98, 1);
        _rfBuilder.Click += async (_, _) =>
        {
            var cancel = _rfStatus?.BuilderActive == true;
            var message = cancel ? "Cancel journal building? The current safe operation will finish, the previous channel will be restored, and the saved journal will be preserved."
                : "Place connected controllers at their usual farthest operating distance. This tests all 14 channels for about 60 seconds each, takes roughly 15 minutes, and saves the winning startup channel and journal. Start?";
            if (await ConfirmAsync(cancel ? "Cancel RF journal" : "Build RF journal", message)) await SendRfActionAsync(101, cancel ? (byte)0 : (byte)1);
        };
        _rfTimer.Tick += async (_, _) => await PollRfAsync();
        Closed += (_, _) => StopRfPanel();
    }

    private void UpdateRfCapability(PuckStatusSnapshot status)
    {
        if (!status.HasRfRecovery) { StopRfPanel(); return; }
        RfTab.IsEnabled = true;
        if (_rfCancellation is null)
        {
            _rfCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _rfLastRefresh = DateTimeOffset.MinValue;
            _rfTimer.Start();
        }
    }

    private void StopRfPanel()
    {
        _rfTimer.Stop(); _rfCancellation?.Cancel(); _rfCancellation?.Dispose(); _rfCancellation = null;
        _rfStatus = null; _rfPendingField = null; RfTab.IsEnabled = false;
        _rfSummary.Text = "Connect a puck with RF recovery support."; _rfWorkflow.Text = ""; _rfError.Text = "";
        _rfRows.Children.Clear(); _rfButtons.Clear(); _rfChannelViews.Clear();
    }

    private async Task PollRfAsync()
    {
        var cadence = _rfPendingField is not null || _rfStatus?.SurveyActive == true || _rfStatus?.HandoffActive == true ? 100
            : _rfStatus?.BuilderActive == true ? 500 : 2000;
        if (_rfCancellation is not { } cancellation || _rfExchanging || _busy || !_profileDevice.IsConnected ||
            (DateTimeOffset.UtcNow - _rfLastRefresh).TotalMilliseconds < cadence) return;
        _rfExchanging = true; SyncRfButtons();
        try
        {
            await _deviceOperations.RunAsync(async token =>
            {
                var status = await _client.RfCommandAsync(97, 1, token);
                if (!token.IsCancellationRequested) RenderRfStatus(status);
            }, cancellation.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { _rfError.Text = "RF status unavailable: " + FlattenException(exception); }
        finally { _rfLastRefresh = DateTimeOffset.UtcNow; _rfExchanging = false; SyncRfButtons(); }
    }

    private async Task SendRfActionAsync(byte field, byte value)
    {
        if (_rfCancellation is not { } cancellation || _rfExchanging || _busy || _rfStatus is null) return;
        if (field is 99 or 100 && _rfStatus.Channels.All(channel => channel.Channel != value)) return;
        PauseAutomation("An RF recovery operation was requested.");
        _rfPendingField = field; _rfPendingSince = DateTimeOffset.UtcNow;
        _rfSurveyGeneration = _rfStatus.AmbientGeneration; _rfRequestedChannel = value; _rfSawHandoff = false;
        _rfExchanging = true; _rfError.Text = ""; SyncRfButtons();
        try
        {
            await RunBusyAsync(async lifetimeToken =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, cancellation.Token);
                var status = await _client.RfCommandAsync(field, value, linked.Token);
                if (!linked.IsCancellationRequested) RenderRfStatus(status);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { _rfPendingField = null; _rfError.Text = "RF command outcome unknown: " + FlattenException(exception); }
        finally { _rfExchanging = false; _rfLastRefresh = DateTimeOffset.UtcNow; SyncRfButtons(); }
    }

    private void RenderRfStatus(RfRecoveryStatus status)
    {
        _rfStatus = status;
        if (_rfPendingField == 98 && (status.SurveyFailure != 0 || !status.SurveyActive && status.AmbientGeneration != _rfSurveyGeneration)) _rfPendingField = null;
        if (_rfPendingField == 99)
        {
            _rfSawHandoff |= status.HandoffActive;
            if (!status.HandoffActive && (status.CurrentChannel == _rfRequestedChannel || _rfSawHandoff))
            {
                _rfError.Text = status.CurrentChannel == _rfRequestedChannel ? "Channel hop complete." : "Channel hop rolled back.";
                _rfPendingField = null;
            }
        }
        if (_rfPendingField == 100 || _rfPendingField == 101 && (_rfRequestedChannel == 0 ? !status.BuilderActive : status.BuilderPhase != 0)) _rfPendingField = null;
        if (_rfPendingField is not null && DateTimeOffset.UtcNow - _rfPendingSince > TimeSpan.FromSeconds(120) && !status.Busy)
        { _rfError.Text = "The requested RF operation did not report completion. Refresh status before retrying."; _rfPendingField = null; }
        _rfSummary.Text = $"Active Ch {status.CurrentChannel} · Target {(status.TargetChannel == 0 ? "none" : status.TargetChannel)} · Startup Ch {(status.StartupChannel == 0 ? 18 : status.StartupChannel)} · Journal #{status.JournalSequence} · Writes this boot {status.JournalWrites}";
        string[] phases = ["Idle", "Waiting for neutral", "Authorizing", "Switching", "Acquiring", "Reconciling", "Rolling back", "Reacquiring"];
        string[] builder = ["Idle", "Preparing / ambient survey", "Hopping", "Settling", "Measuring", "Between channels", "Selecting best", "Final hop", "Saving", "Paused / waiting for controllers", "Complete", "Canceled", "Failed"];
        string[] failures = ["", "no live controller", "RF workflow busy", "journal storage full", "no valid channel", "final hop failed", "journal save failed", "journal write incomplete", "controller idle timeout unavailable", "startup save failed", "ambient survey failed"];
        var handoff = status.HandoffPhase < phases.Length ? phases[status.HandoffPhase] : $"Phase {status.HandoffPhase}";
        var build = status.BuilderPhase < builder.Length ? builder[status.BuilderPhase] : $"Phase {status.BuilderPhase}";
        var failure = status.BuilderFailure < failures.Length ? failures[status.BuilderFailure] : $"Code {status.BuilderFailure}";
        _rfWorkflow.Text = $"Handoff: {handoff} · {TimeSpan.FromMilliseconds(Math.Min(status.HandoffElapsedMs, 86400000000UL)):g} · Neutral {status.NeutralMs}/250 ms · Wait reason {status.WaitReason}\n" +
            $"Survey: {(status.SurveyActive ? "running / pending" : status.SurveyFailure != 0 ? "failed" : "idle")} · Ch {status.SurveyChannel} · Generation {status.AmbientGeneration} · Retry {status.SurveyRetry}/5 · Failure {status.SurveyFailure} on Ch {status.SurveyFailureChannel}\n" +
            $"Journal: {build} · Channel {Math.Min(status.BuilderIndex + 1, status.Channels.Count)}/{status.Channels.Count} · Ch {status.BuilderChannel} · {status.BuilderProgress}/60 s · Best Ch {status.BuilderBestChannel} · {failure}\n" +
            $"Cooldown {status.CooldownSeconds}s · Excluded Ch {status.FailedTarget} · Participants 0x{status.BuilderParticipantMask:X2}";
        if (!status.Channels.Select(channel => channel.Channel).SequenceEqual(_rfChannelViews.Keys))
        {
            _rfRows.Children.Clear(); _rfButtons.Clear(); _rfChannelViews.Clear();
            foreach (var channel in status.Channels)
            {
                var panel = new StackPanel { Spacing = 5 };
                var details = ProfileText(""); panel.Children.Add(details);
                var controls = new WrapPanel();
                var ambient = ProfileText(""); controls.Children.Add(ambient);
                var noise = new ProgressBar { Minimum = 0, Maximum = 100, Width = 100, Height = 12, Margin = new Thickness(10) };
                controls.Children.Add(noise);
                var hop = new Button(); var startup = new Button();
                hop.Click += async (_, _) => await SendRfActionAsync(99, channel.Channel);
                startup.Click += async (_, _) => await SendRfActionAsync(100, channel.Channel);
                controls.Children.Add(hop); controls.Children.Add(startup); panel.Children.Add(controls); _rfRows.Children.Add(panel);
                _rfButtons.Add((channel.Channel, hop, startup)); _rfChannelViews.Add(channel.Channel, (details, ambient, noise));
            }
        }
        foreach (var channel in status.Channels)
        {
            var view = _rfChannelViews[channel.Channel];
            var names = new[] { "unexplored", "good", "poor", "mixed" };
            view.Details.Text = $"Ch {channel.Channel} · {2400 + channel.Channel} MHz · {(channel.Designation < names.Length ? names[channel.Designation] : "unknown")} · Worst {channel.WorstPercent}% · Mean {channel.MeanPercent}% · Confidence {channel.Confidence} · Trials {channel.Trials} · Penalty {channel.Penalty} · Recent {channel.RecentOrder}";
            view.Ambient.Text = channel.AmbientRssi == 0 ? "Ambient: not sampled" : $"Ambient: -{channel.AmbientRssi} dBm";
            view.Noise.Value = channel.AmbientRssi;
        }
        foreach (var (channel, hop, startup) in _rfButtons)
        {
            hop.Content = channel == status.CurrentChannel ? "Active" : channel == status.TargetChannel ? "Target" : "Hop";
            startup.Content = channel == status.StartupChannel ? "Startup ✓" : "Startup";
        }
        SyncRfButtons();
    }

    private void SyncRfButtons()
    {
        var unavailable = _rfExchanging || _busy || _rfStatus is null || _rfCancellation is null;
        var survey = _rfStatus?.SurveyActive == true || _rfPendingField == 98;
        var builder = _rfStatus?.BuilderActive == true;
        var handoff = _rfStatus?.HandoffActive == true;
        _rfSurvey.IsEnabled = !unavailable && !survey && !builder && _rfPendingField is null;
        _rfBuilder.Content = builder ? "Cancel journal build" : "Build RF journal";
        _rfBuilder.IsEnabled = !unavailable && !survey && _rfPendingField is null && _rfStatus?.BuilderPhase != 8 && (builder || !handoff || _rfStatus?.HandoffPhase == 1);
        foreach (var (channel, hop, startup) in _rfButtons)
        {
            hop.IsEnabled = !unavailable && !survey && !builder && !handoff && _rfPendingField is null && channel != _rfStatus?.CurrentChannel;
            startup.IsEnabled = !unavailable && !survey && _rfPendingField is null && channel != _rfStatus?.StartupChannel;
        }
    }
}

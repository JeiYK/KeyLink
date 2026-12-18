using System.Net;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeyLink.Core;
using KeyLink.Desktop;
using KeyLink.Desktop.Collaboration.Clipboard;
using KeyLink.Desktop.Collaboration.Input;
using KeyLink.Desktop.Collaboration.Topology;
using KeyLink.Desktop.Platform.Input;
using KeyLink.Desktop.Views.Controls;
using KeyLink.Desktop.Views.Themes;
using KeyLink.Network;
using KeyLink.Protocol.V2;
using KeyLink.Topology;

internal static class DesktopCollaborationChecks
{
    public static Task RunAsync()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
                using var loop = new CancellationTokenSource();
                Dispatcher.UIThread.Post(async () =>
                {
                    try { await CheckAsync(); result.TrySetResult(); }
                    catch (Exception error) { result.TrySetException(error); }
                    finally { loop.Cancel(); }
                });
                Dispatcher.UIThread.MainLoop(loop.Token);
            }
            catch (Exception error) { result.TrySetException(error); }
        }) { IsBackground = true };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static async Task CheckAsync()
    {
        string directory = Directory.CreateTempSubdirectory("keylink-desktop-check-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = timeout.Token;
        try
        {
            (PixelSize Resolution, PixelSize Client)[] windowSizes =
            [
                (new(1280, 720), new(700, 450)),
                (new(1600, 900), new(882, 567)),
                (new(1920, 1080), new(1050, 675)),
                (new(2560, 1440), new(1400, 900)),
                (new(3440, 1440), new(1400, 900)),
                (new(1440, 2560), new(784, 504)),
                (new(3840, 2160), new(2100, 1350))
            ];
            foreach (var (resolution, client) in windowSizes)
                Require(MainWindow.ClientSizeForResolution(resolution) == client,
                    $"A {resolution} display must use {client} for the startup and minimum client sizes.");
            await CheckThemesAsync(token);
            await CheckPageScrollingAsync(token);
            if (OperatingSystem.IsWindows()) await CheckWindowsResizeAsync(token);
            await CheckGroupDragAsync(token);
            await CheckClipboardPreviewAsync(token);
            await ScreenshotChecks.RunAsync(token);
            var a = new LocalNode(Guid.CreateVersion7(), "Device A");
            var b = new LocalNode(Guid.CreateVersion7(), "Device B");
            var aPeers = new List<TrustedPeer>();
            var bPeers = new List<TrustedPeer>();
            Task<bool> Approve(PairingPrompt _, CancellationToken __) => Task.FromResult(true);
            var accepted = new TaskCompletionSource<PairingOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var aService = new PairingService(PairingIdentity.Load(a, create => create()),
                id => aPeers.SingleOrDefault(peer => peer.Id == id), aPeers.Add, Approve, _ => Task.CompletedTask,
                port: 0, enableCollaboration: true);
            await using var bService = new PairingService(PairingIdentity.Load(b, create => create()),
                id => bPeers.SingleOrDefault(peer => peer.Id == id), bPeers.Add, Approve,
                result => { accepted.TrySetResult(result); return Task.CompletedTask; }, port: 0, enableCollaboration: true);
            var bDiscovery = new DiscoveredDevice(b.Id, b.Name, Platform.Windows, IPAddress.Loopback, bService.Port, true);
            Require(await aService.PairAsync(bDiscovery, Approve, token) == PairingOutcome.Success
                && await accepted.Task.WaitAsync(token) == PairingOutcome.Success, "Desktop fixtures must pair.");

            var aConnections = aService.Connections!;
            var bConnections = bService.Connections!;
            var aNative = new FakeInput();
            var bNative = new FakeInput { Available = false, UnsupportedKey = 101 };
            ScreenBounds[] aScreens = [new(0, 0, 1000, 800), new(-700, -180, 700, 700)];
            ScreenBounds[] bScreens = [new(0, 0, 1000, 600), new(1000, -200, 600, 800)];
            var relative = new SharedPlacement(1000, 480, 1, a.Id);
            SharedPlacement? reverse = null;
            using var aInput = new InputCollaboration(a.Id, aConnections, aNative, () => aScreens,
                _ => ScreenSide.Right, _ => new ScreenPoint(relative.X, relative.Y))
            {
                CrossingPosition = CrossingPositionMode.Proportional
            };
            using var bInput = new InputCollaboration(b.Id, bConnections, bNative, () => bScreens,
                _ => ScreenSide.Left, _ => reverse is null ? null : new ScreenPoint(reverse.X, reverse.Y));
            var aClipboard = new FakeClipboard();
            var bClipboard = new FakeClipboard();
            using var aSync = new ClipboardCollaboration(a.Id, aConnections, aClipboard, enabled: true);
            using var bSync = new ClipboardCollaboration(b.Id, bConnections, bClipboard, enabled: false);

            SessionGrant? grant = null;
            (ErrorCode Reason, string Detail, bool Local)? aRejection = null, bRejection = null;
            aInput.SessionRejected += (reason, detail, local) => aRejection = (reason, detail, local);
            bInput.SessionRejected += (reason, detail, local) => bRejection = (reason, detail, local);
            Action<Envelope>? afterA = null;
            Action<Envelope>? afterB = null;
            var allowAcknowledgment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Wire(aConnections, aInput, aSync, processed: envelope => afterA?.Invoke(envelope),
                beforeDispatch: (envelope, cancellation) => envelope.SessionAccepted is { Accepted: true }
                    ? allowAcknowledgment.Task.WaitAsync(cancellation) : Task.CompletedTask);
            Wire(bConnections, bInput, bSync, envelope =>
            {
                grant = envelope.SessionGrant ?? grant;
                if (envelope.TopologyUpdateRequest is { } layout)
                    reverse = SharedPlacement.Read(a.Id, b.Id, layout, reverse) ?? reverse;
            }, processed: envelope => afterB?.Invoke(envelope));
            aConnections.Update(aPeers.ToArray(), [bDiscovery]);
            bConnections.Update(bPeers.ToArray(), []);
            await WaitFor(() => aInput.RemoteDisplay(b.Id) is not null && bInput.RemoteDisplay(a.Id) is not null
                && aInput.Available, token, "display report without target input permission");
            Require(aInput.RemoteScreens(b.Id).SequenceEqual(bScreens) && aInput.RemoteInputReady(b.Id) == false,
                "A connected device must report its screen layout even without system input permission.");
            aNative.Physical(new(InputKind.Move, 0, 999, 420, 8));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
            Require(!aInput.Preparing && aInput.Target is null && grant is null && aNative.Cursor == new ScreenPoint(999, 420),
                "Input must stay local while the visible target lacks system permissions.");
            bNative.Available = true;
            await WaitFor(() => aInput.RemoteInputReady(b.Id) == true, token, "target granting input permission");
            Require(bInput.RemoteScreens(a.Id).SequenceEqual(aScreens), "A's primary and extension must be reported as one group.");
            var snapped = DeviceScreenLayout.Snap(bScreens, aScreens, new ScreenPoint(1440, 480));
            Require(snapped == new ScreenPoint(relative.X, relative.Y), "A drag should snap the two neighboring edges while retaining the vertical offset.");
            Require(DeviceScreenLayout.MapAlong(new ScreenBounds(-1200, 0, 1201, 800), new ScreenBounds(-900, -900, 801, 901),
                ScreenSide.Top, -900) == -700, "Vertical crossings must map the horizontal percentage even with negative origins.");
            CheckSnapDirections();
            Require(aConnections.GetChannel(b.Id)!.Send(new Envelope { TopologyUpdateRequest = relative.Write(b.Id) }),
                "The new placement must fit on the interactive channel.");
            await WaitFor(() => reverse is { X: -1000, Y: -480 }, token, "shared group layout");
            Require(SharedPlacement.Read(a.Id, b.Id, relative.Write(b.Id), reverse) is null,
                "Replaying the saved revision must not reset the layout.");
            aNative.Physical(new(InputKind.Move, 0, 999, 410, 0, 10));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
            Require(aNative.Cursor == new ScreenPoint(999, 410), "Moving parallel to the screen edge must not trigger a handoff.");

            bNative.Physical(new(InputKind.KeyDown, 225, 0, 0));
            await Task.Delay(500, token);
            aNative.Physical(new(InputKind.Move, 0, 999, 420, 7));
            await WaitFor(() => aRejection is not null, token, "local keyboard rejection reaching the source");
            Require(aRejection == (ErrorCode.TargetBusy, "local-input", false)
                && bRejection == (ErrorCode.TargetBusy, "local-input", true)
                && !aInput.Preparing && aInput.Target is null && bInput.Source is null,
                "A real held target key must block the handoff and both endpoints must identify the reason.");
            bNative.Physical(new(InputKind.KeyUp, 225, 0, 0));
            using var macCapture = new MacInput();
            macCapture.CaptureModifier(bNative.Physical, 57, 0x10000, 0, 0);
            await Task.Delay(500, token);

            aNative.Physical(new(InputKind.KeyDown, 225, 0, 0));
            aNative.Physical(new(InputKind.KeyDown, 101, 0, 0));
            aNative.Physical(new(InputKind.ButtonDown, 1, 992, 420));
            aNative.Physical(new(InputKind.Move, 0, 999, 420, 7));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
            Require(aNative.Cursor == new ScreenPoint(500, 400), "Outward movement must start the handoff on the next input dispatch without a dwell timer.");
            await WaitFor(() => bInput.Source == a.Id, token, "target accepting the handoff");
            Require(bNative.Keys.SetEquals([225]) && bNative.Buttons.Contains(1) && bNative.Cursor == new ScreenPoint(2, 315),
                "A lit Caps Lock must allow handoff. Replay supported held input at the proportional entry point and skip the unmapped key.");
            Require(aNative.Physical(new(InputKind.Move, 0, 540, 400, 40)), "Source must suppress local movement.");
            await WaitFor(() => bNative.Cursor == new ScreenPoint(42, 315), token, "remote movement before acknowledgment");
            Require(aInput.Preparing && aInput.Target is null, "Movement must reach the target before the source processes the acknowledgment.");

            aNative.Physical(new(InputKind.KeyDown, 4, 0, 0));
            aNative.Physical(new(InputKind.Move, 0, 510, 400, 10));
            await Task.Delay(40, token);
            Require(!bNative.Keys.Contains(4) && bNative.Cursor == new ScreenPoint(42, 315),
                "Keys and movement ordered after them must wait for the acknowledgment.");
            allowAcknowledgment.SetResult();
            await WaitFor(() => aInput.Target == b.Id && bNative.Keys.Contains(4) && bNative.Cursor == new ScreenPoint(52, 315),
                token, "acknowledged handoff flushing buffered input");
            Require(aInput.LastHandoffMilliseconds is >= 0, "The source must measure a confirmed handoff.");
            aNative.Physical(new(InputKind.KeyUp, 4, 0, 0));
            Require(aNative.Physical(new(InputKind.Move, 0, 1540, 400, 1000)), "Movement inside the target group should remain remote.");
            await WaitFor(() => bNative.Cursor == new ScreenPoint(1052, 315), token, "crossing to target extension");
            Require(grant is not null, "The target must observe the authenticated grant.");
            int keyReleasesBeforeGap = bNative.KeyReleases;
            var gap = new InputBatch
            {
                SessionId = grant!.SessionId, LeaseId = grant.LeaseId, TargetEpoch = grant.TargetEpoch,
                InputSourceDeviceId = grant.InputSourceDeviceId, ActiveTargetDeviceId = grant.ActiveTargetDeviceId,
                FirstSequence = 10, LastSequence = 10
            };
            gap.Events.Add(new InputEvent { Sequence = 10, KeyUp = new KeyUp { Key = new KeyStroke { UsagePage = 7, UsageId = 225 } } });
            Require(aConnections.GetChannel(b.Id)!.Send(new Envelope { InputBatch = gap }), "The test sequence gap must be delivered.");
            await WaitFor(() => bNative.KeyReleases > keyReleasesBeforeGap && bNative.Keys.Contains(225) && bNative.Buttons.Contains(1),
                token, "held-state resynchronization");
            Require(aInput.Target == b.Id && bInput.Source == a.Id, "Resync must preserve the existing input route.");
            Require(bInput.ResyncRequests == 1, "The receiver must record a single resync for the sequence gap.");
            aNative.Physical(new(InputKind.KeyUp, 101, 0, 0));
            aNative.Physical(new(InputKind.Move, 0, -500, 400, -1000));
            await WaitFor(() => bNative.Cursor == new ScreenPoint(52, 315), token, "return from the extension to the adjacent screen");
            aNative.Physical(new(InputKind.Move, 0, 440, 400, -60));
            await WaitFor(() => aNative.Cursor == new ScreenPoint(997, 420) && bInput.Source is null, token, "percentage return to source");
            Require(aInput.Target is null && aNative.Keys.Contains(225) && aNative.Buttons.Contains(1),
                "One outward movement must return to the equivalent source position and restore held inputs.");

            aInput.CrossingPosition = CrossingPositionMode.Coordinates;
            await Task.Delay(110, token);
            aNative.Physical(new(InputKind.Move, 0, 999, 530, 2, 110));
            await WaitFor(() => aInput.Target == b.Id && bNative.Cursor == new ScreenPoint(2, 50), token,
                "coordinate crossing with a vertical placement offset");
            aNative.Physical(new(InputKind.Move, 0, 496, 446, -4, 46));
            await WaitFor(() => aNative.Cursor == new ScreenPoint(997, 576) && bInput.Source is null, token,
                "coordinate return with the reverse placement offset");

            await Task.Delay(110, token);
            aNative.Physical(new(InputKind.Move, 0, 999, 420));
            await WaitFor(() => aInput.Target == b.Id && bInput.Source == a.Id && bNative.Cursor == new ScreenPoint(2, 6), token,
                "handoff from a clipped Windows edge event clamped to the target edge");
            bNative.Physical(new(InputKind.Move, 0, 160, 100, 158, 94));
            Require(bInput.Source is null && bNative.Keys.Count == 0 && bNative.Buttons.Count == 0,
                "Real target input must immediately release remote keys and buttons.");
            await WaitFor(() => aInput.Target is null, token, "return after target preemption");
            aNative.Physical(new(InputKind.KeyUp, 225, 0, 0));
            aNative.Physical(new(InputKind.ButtonUp, 1, 0, 0));

            await aClipboard.SetTextAsync("同步关闭时的文本");
            await Task.Delay(600, token);
            Require(bClipboard.Text is null, "Both peers must enable clipboard sync.");
            bSync.SetEnabled(true);
            await WaitFor(() => aSync.ConnectedCount == 1 && bSync.ConnectedCount == 1, token, "mutual clipboard opt-in");
            bClipboard.CopyDelayedText("B → A：复制粘贴");
            bSync.NotifySystemChange();
            await WaitFor(() => aClipboard.Text == "B → A：复制粘贴", token, "B-to-A clipboard text");
            await Task.Delay(500, token);
            Require(bSync.Records.Count == 1 && bSync.Records[0].Peer is null && aSync.Records.Count == 2
                && aSync.Records[0].Peer == b.Id, "A remotely applied clipboard must not echo.");
            string original = "B → A：复制粘贴";
            var originalRecord = bSync.Records[0];
            await aClipboard.SetTextAsync("A → B");
            await WaitFor(() => bClipboard.Text == "A → B", token, "A-to-B clipboard text");

            using var image = new WriteableBitmap(new PixelSize(2, 2), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Premul);
            using var secondImage = new WriteableBitmap(new PixelSize(3, 2), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Premul);
            aClipboard.CopyImages(image, secondImage);
            await WaitFor(() => bSync.Records.FirstOrDefault()?.Content?.AdditionalImages.Count == 1, token, "multi-image clipboard");
            var imageRecord = bSync.Records[0];
            Require(ClipboardCollaboration.Images(imageRecord.Content!).Select(item => item.Width).SequenceEqual([2u, 3u]),
                "The remote history must retain the image order.");
            int historyCount = bSync.Records.Count;
            var previousTime = originalRecord.Time;
            Require(await bSync.CopyToLocalAsync(originalRecord) && bClipboard.Text == original
                && ReferenceEquals(bSync.Records[0], originalRecord) && bSync.Records.Count == historyCount
                && originalRecord.Time > previousTime,
                "Copying from history must restore the full item and move the existing record to the top.");
            Require(await bSync.CopyToLocalAsync(originalRecord) && ReferenceEquals(bSync.Records[0], originalRecord)
                && bSync.Records.Count == historyCount, "Copying the same entry repeatedly must never add a record.");
            await Task.Delay(250, token);
            Require(aClipboard.ImageWidths.SequenceEqual([2, 3]) && bSync.Records.Count == historyCount,
                "Copying from history must suppress echoes.");
            Require(await bSync.CopyToLocalAsync(imageRecord) && bClipboard.ImageWidths.SequenceEqual([2, 3]),
                "Copying an image record must restore all images in order.");

            string send = Path.Combine(directory, "发送.bin");
            byte[] payload = new byte[900_000];
            new Random(42).NextBytes(payload);
            await File.WriteAllBytesAsync(send, payload, token);
            string secondFile = Path.Combine(directory, "笔记.txt");
            await File.WriteAllTextAsync(secondFile, original, token);
            bClipboard.CopyFiles(send, secondFile);
            await WaitFor(() => aSync.Offers.Count == 1, token, "file clipboard offer");
            var firstOffer = aSync.Offers.Single();
            var receivedRecord = aSync.Records[0];
            Require(receivedRecord.Content!.FileList.Entries.Select(entry => entry.Name).SequenceEqual(["发送.bin", "笔记.txt"])
                && !await aSync.CopyToLocalAsync(aSync.Records[0]), "The file record must preserve ordered names and require actual files.");
            bClipboard.CopyFiles(secondFile);
            await WaitFor(() => aSync.Offers.Count == 2, token, "second file clipboard offer");
            string destination = Directory.CreateDirectory(Path.Combine(directory, "received")).FullName;
            aSync.RequestFiles(firstOffer, destination);
            await WaitFor(() => aSync.CompletedTransfers == 1 && bSync.CompletedTransfers == 1, token, "verified file transfer");
            string received = Directory.GetFiles(destination, "*.bin", SearchOption.AllDirectories).Single();
            Require((await File.ReadAllBytesAsync(received, token)).SequenceEqual(payload), "Received file bytes must match.");
            Require(await aSync.CopyToLocalAsync(receivedRecord)
                && aClipboard.Paths.Select(Path.GetFileName).SequenceEqual(["发送.bin", "笔记.txt"])
                && ReferenceEquals(aSync.Records[0], receivedRecord),
                "Received files must become locally pasteable in the original order.");
            File.Delete(received);
            Require(!await aSync.CopyToLocalAsync(aSync.Records[0]), "Deleted files must fail without creating a new history entry.");

            string cancelSource = Path.Combine(directory, "取消测试.bin");
            const int cancellationFileSize = 32 * 1024 * 1024;
            using (var file = File.Create(cancelSource)) file.SetLength(cancellationFileSize);
            bClipboard.CopyFiles(cancelSource);
            await WaitFor(() => aSync.Offers.Any(offer => offer.List.Entries[0].Name == "取消测试.bin"),
                token, "cancellable file offer");
            var cancelOffer = aSync.Offers.Single(offer => offer.List.Entries[0].Name == "取消测试.bin");
            string cancelDestination = Directory.CreateDirectory(Path.Combine(directory, "cancelled")).FullName;
            TransferCancelAck? cancelAck = null;
            bool cancelAsSender = false;
            bool firstChunk = false;
            afterA = envelope =>
            {
                cancelAck = envelope.TransferCancelAck ?? cancelAck;
                if (envelope.TransferChunk is null || firstChunk) return;
                firstChunk = true;
                Require(aSync.ReceiveProgress is { Bytes: > 0, Started: > 0, FileNumber: 1, FileCount: 1 } progress
                    && progress.Peer == b.Id && progress.File == "取消测试.bin" && progress.TotalBytes == cancellationFileSize,
                    "Receiver progress must report actual written bytes and identify the active file.");
                Require(bSync.SendProgress is { Started: > 0 } sent && sent.Peer == a.Id && sent.TotalBytes == cancellationFileSize,
                    "Sender progress must identify the destination and total size.");
                if (cancelAsSender)
                {
                    Require(bSync.CanCancelSend, "The test must stop the sender before it commits the file.");
                    bSync.CancelSending();
                }
                else aSync.CancelReceiving();
            };
            afterB = envelope => cancelAck = envelope.TransferCancelAck ?? cancelAck;
            aSync.RequestFiles(cancelOffer, cancelDestination);
            await WaitFor(() => cancelAck is { Accepted: true, TempCleaned: true, FinalStatus: TransferTaskStatus.TransferStatusCancelled }
                && !aSync.ReceivingFiles && !bSync.SendingFiles, token, "receiver cancels partially written file");
            Require(aSync.TransferStatus == "已取消接收。" && bSync.TransferStatus == "对方已取消文件接收。"
                && !Directory.EnumerateFileSystemEntries(cancelDestination).Any(),
                "Receiver cancellation must update both peers and remove staging data.");

            cancelAsSender = true;
            firstChunk = false;
            cancelAck = null;
            aSync.RequestFiles(cancelOffer, cancelDestination);
            await WaitFor(() => cancelAck is { Accepted: true, TempCleaned: true, FinalStatus: TransferTaskStatus.TransferStatusCancelled }
                && !aSync.ReceivingFiles && !bSync.SendingFiles, token, "sender cancels partially written file");
            Require(aSync.TransferStatus == "对方已取消发送。" && bSync.TransferStatus == "已取消发送。"
                && !Directory.EnumerateFileSystemEntries(cancelDestination).Any(),
                "Sender cancellation must update both peers and remove staging data.");

            afterA = null;
            afterB = null;
            aSync.RequestFiles(cancelOffer, cancelDestination);
            await WaitFor(() => aSync.CompletedTransfers == 2 && bSync.CompletedTransfers == 2, token, "verified retry after cancellation");
            string retryFile = Directory.GetFiles(cancelDestination, "取消测试.bin", SearchOption.AllDirectories).Single();
            Require(new FileInfo(retryFile).Length == cancellationFileSize
                && !Directory.EnumerateDirectories(cancelDestination, "*.partial").Any(),
                "Retrying the same offer must complete and publish exactly the verified file.");

            bSync.SetAllowedTypes(ClipboardTypes.Files);
            var unchanged = bSync.Records[0];
            await aClipboard.SetTextAsync("仅保留本机历史");
            await WaitFor(() => aSync.Records[0].Content?.Text?.Utf8Text == "仅保留本机历史", token, "local history with text sync excluded");
            await Task.Delay(250, token);
            Require(bClipboard.Text is null && ReferenceEquals(bSync.Records[0], unchanged),
                "A disabled content type must neither replace the remote clipboard nor create a remote record.");

            aClipboard.CopyFiles(secondFile);
            await WaitFor(() => bSync.Offers.Count == 1 && aSync.Records[0].Content?.FileList is not null,
                token, "file offer to be evicted");
            var outgoing = aSync.Records[0];
            var remoteOffer = bSync.Offers.Single();
            var incoming = bSync.Records[0];
            ClipboardCollaboration.ClipRecord? firstEvictedText = null;
            for (int i = 0; i < ClipboardCollaboration.HistoryLimit + 2; i++)
            {
                string next = $"离线记录 {i}";
                await aClipboard.SetTextAsync(next);
                await WaitFor(() => aSync.Records[0].Content?.Text?.Utf8Text == next, token, "local clipboard history");
                if (i == 0) firstEvictedText = aSync.Records[0];
            }
            Require(aSync.Records.Count == 20 && aSync.Records[^1].Content?.Text?.Utf8Text == "离线记录 2"
                && firstEvictedText is { Content: null } && outgoing is { Content: null, Paths: null }
                && receivedRecord is { Content: null, Paths: null } && aSync.Offers.Count == 0,
                "Evicted records must release their payloads and discard pending incoming offers.");
            Require(!await aSync.CopyToLocalAsync(firstEvictedText!), "An evicted record must no longer be copyable.");
            bSync.RequestFiles(remoteOffer, destination);
            await WaitFor(() => !bSync.ReceivingFiles && bSync.TransferStatus == "对方无法提供此文件清单，请重新复制后重试。",
                token, "evicted outgoing file offer rejection");
            for (int i = 0; i < ClipboardCollaboration.HistoryLimit; i++)
            {
                string next = $"B 的本机记录 {i}";
                await bClipboard.SetTextAsync(next);
                await WaitFor(() => bSync.Records[0].Content?.Text?.Utf8Text == next, token, "remote side history eviction");
            }
            Require(bSync.Offers.Count == 0 && incoming.Content is null && imageRecord.Content is null,
                "Evicting incoming file and image records must release their payloads and pending offers.");
            aSync.SetEnabled(false);
            var oldest = aSync.Records[^1];
            Require(await aSync.CopyToLocalAsync(oldest) && ReferenceEquals(aSync.Records[0], oldest)
                && aSync.Records.Count == 20 && aClipboard.Text == "离线记录 2",
                "Existing history must remain pasteable while sync is paused.");
            aSync.ClearRecords();
            Require(aSync.Records.Count == 0 && oldest.Content is null && aClipboard.Text == "离线记录 2",
                "Clearing history must release its payloads and preserve the OS clipboard.");
            await WaitFor(() => aConnections.GetDiagnostics().Samples > 0, token, "interactive heartbeat samples");
            var diagnostics = aConnections.GetDiagnostics();
            Require(diagnostics is { Interactive: 1, Bulk: 1, P50Milliseconds: >= 0, P95Milliseconds: >= 0 }
                && diagnostics.P95Milliseconds >= diagnostics.P50Milliseconds,
                "Diagnostics must read live channel counts and ordered percentiles from real TLS pings.");
            Console.WriteLine("PASS: grouped screen layout, input handoff and resync, bidirectional clipboard, verified file reception, transfer progress and cancellation in both directions, retry, 20-entry history, promotion, and preview limits.");
            aSync.Dispose();
            bSync.Dispose();
            await CheckTransferResumeAsync(a.Id, b.Id, aConnections, bConnections, directory, token);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task CheckTransferResumeAsync(Guid a, Guid b, TrustedConnections aConnections,
        TrustedConnections bConnections, string directory, CancellationToken token)
    {
        const int mib = 1024 * 1024;
        string destination = Directory.CreateDirectory(Path.Combine(directory, "resume-destination")).FullName;
        string aState = Path.Combine(directory, "resume-a");
        string bState = Path.Combine(directory, "resume-b");
        var aClipboard = new FakeClipboard();
        var bClipboard = new FakeClipboard();
        ClipboardCollaboration receiver = new(a, aConnections, aClipboard, enabled: true, aState);
        ClipboardCollaboration sender = new(b, bConnections, bClipboard, enabled: true, bState);
        int interruptions = 0;
        bool restarted = false;
        bool checkChangedSource = false;
        bool interruptedChangedSource = false;
        var resumedOffsets = new List<(ulong Offset, bool Restarted)>();
        var firstChunkOn = new HashSet<PeerChannel>();
        void ConnectionChanged() => Dispatcher.UIThread.Post(() =>
        {
            receiver.ConnectionsChanged();
            sender.ConnectionsChanged();
        });

        Task FromReceiver(PeerChannel channel, Envelope envelope, CancellationToken ct) => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (channel.Kind == ConnectionKind.Bulk && !ct.IsCancellationRequested) await sender.ReceiveAsync(channel, envelope, ct);
        });
        Task FromSender(PeerChannel channel, Envelope envelope, CancellationToken ct) => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (channel.Kind != ConnectionKind.Bulk || ct.IsCancellationRequested) return;
            await receiver.ReceiveAsync(channel, envelope, ct);
            if (envelope.TransferChunk is not { } chunk) return;
            if (firstChunkOn.Add(channel)) resumedOffsets.Add((chunk.Offset, restarted));
            ulong end = chunk.Offset + chunk.ChunkSize;
            if (checkChangedSource && !interruptedChangedSource && end == 2 * mib)
            {
                interruptedChangedSource = true;
                channel.Abort();
            }
            else if (interruptions == 0 && end == 2 * mib || interruptions == 1 && end == 7 * mib)
            {
                interruptions++;
                channel.Abort();
                if (interruptions == 2)
                {
                    receiver.Dispose();
                    sender.Dispose();
                    receiver = new ClipboardCollaboration(a, aConnections, aClipboard, enabled: true, aState);
                    sender = new ClipboardCollaboration(b, bConnections, bClipboard, enabled: true, bState);
                    restarted = true;
                }
            }
        });
        aConnections.Received += FromSender;
        bConnections.Received += FromReceiver;
        aConnections.Changed += ConnectionChanged;
        bConnections.Changed += ConnectionChanged;
        try
        {
            await WaitFor(() => receiver.ConnectedCount == 1 && sender.ConnectedCount == 1, token, "resume fixtures exchange permissions");
            string small = Path.Combine(directory, "first.txt");
            string large = Path.Combine(directory, "resume.bin");
            await File.WriteAllTextAsync(small, "first file", token);
            byte[] contents = new byte[12 * mib + 123];
            new Random(610).NextBytes(contents);
            await File.WriteAllBytesAsync(large, contents, token);
            bClipboard.CopyFiles(small, large);
            await WaitFor(() => receiver.Offers.Count == 1, token, "resumable file offer");
            receiver.RequestFiles(receiver.Offers.Single(), destination);
            try
            {
                await WaitFor(() => receiver.CompletedTransfers == 1 && sender.CompletedTransfers == 1,
                    token, "automatic network and restart resume", TimeSpan.FromSeconds(18));
            }
            catch (InvalidOperationException error)
            {
                throw new InvalidOperationException($"Resume offsets: {string.Join(", ", resumedOffsets)}. "
                    + $"Receiver: {receiver.TransferStatus} ({receiver.ReceiveProgress}). Sender: {sender.TransferStatus} ({sender.SendProgress}).", error);
            }
            Require(resumedOffsets.SequenceEqual([(0UL, false), (2UL * mib, false), (6UL * mib, true)]),
                $"Both resumes must send only the missing suffix of the second file. Offsets: {string.Join(", ", resumedOffsets)}.");
            string saved = Directory.GetDirectories(destination).Single();
            Require(await File.ReadAllTextAsync(Path.Combine(saved, "first.txt"), token) == "first file"
                && (await File.ReadAllBytesAsync(Path.Combine(saved, "resume.bin"), token)).SequenceEqual(contents)
                && !File.Exists(Path.Combine(bState, "send.json")),
                "Resumed files must match and sender state must clear after completion.");
            Console.WriteLine("PASS: nonzero file resume offsets after link loss and both clients reloading checkpoints, with verified multi-file contents.");

            checkChangedSource = true;
            string changedDestination = Directory.CreateDirectory(Path.Combine(directory, "changed-source")).FullName;
            bClipboard.CopyFiles(large);
            await WaitFor(() => receiver.Offers.Count == 1, token, "changed source offer");
            receiver.RequestFiles(receiver.Offers.Single(), changedDestination);
            await WaitFor(() => interruptedChangedSource && sender.SendProgress is { Paused: true }
                && receiver.ReceiveProgress is { Paused: true }, token, "changed source interrupted");
            var modified = File.GetLastWriteTimeUtc(large);
            contents[0] ^= 1;
            await File.WriteAllBytesAsync(large, contents, token);
            File.SetLastWriteTimeUtc(large, modified);
            await WaitFor(() => !receiver.ReceivingFiles && !sender.SendingFiles, token, "changed source rejection");
            Require(!Directory.EnumerateFileSystemEntries(changedDestination).Any()
                && sender.TransferStatus == "发送失败，请确认源文件仍可读取。" && receiver.CompletedTransfers == 1,
                "A modified source with the same length and timestamp must not publish files or retain partial data.");
            Console.WriteLine("PASS: changed source bytes are rejected on resume even if the size and timestamp are unchanged.");
        }
        finally
        {
            aConnections.Received -= FromSender;
            bConnections.Received -= FromReceiver;
            aConnections.Changed -= ConnectionChanged;
            bConnections.Changed -= ConnectionChanged;
            receiver.Dispose();
            sender.Dispose();
        }
    }

    private static async Task CheckThemesAsync(CancellationToken token)
    {
        Require(ClientTheme.FromPreference("墨绿").Name == "浅桃粉"
            && ClientTheme.FromPreference("靛青").Name == "薰衣草",
            "Saved theme names must resolve to their replacement themes.");
        Require(ClientTheme.All.Select(theme => ((ISolidColorBrush)theme.Header).Color).Distinct().Count() == ClientTheme.All.Length,
            "Every theme must have a distinct title bar color.");

        var window = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var header = window.FindControl<Border>("WindowHeader")!;
            var logo = window.FindControl<StackPanel>("BrandLogo")!;
            await WaitFor(() => logo.Bounds.Width > 100 && logo.Bounds.Height <= header.Bounds.Height
                && logo.Children.OfType<BrandMark>().Any(mark => mark.Bounds is { Width: > 40 and < 44, Height: > 34 and < 38 }),
                token, "vector brand logo layout");
            var maximize = window.FindControl<Button>("MaximizeButton")!;
            var page = window.FindControl<ContentControl>("PageHost")!;
            var lavender = ClientTheme.FromPreference("薰衣草");
            await ClickNavigationAsync("NavSettings");
            foreach (var theme in ClientTheme.All.Skip(1).Where(theme => theme != lavender).Append(ClientTheme.All[0]).Append(lavender))
            {
                await WaitFor(() => page.GetVisualDescendants().OfType<Button>()
                    .Any(button => AutomationProperties.GetName(button) == theme.Name), token, $"theme picker ({theme.Name})");
                var choice = page.GetVisualDescendants().OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == theme.Name);
                choice.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => Equals(header.Background, theme.Header) && Equals(maximize.Foreground, theme.Muted),
                    token, $"title bar theme ({theme.Name})");
                Require(logo.IsEffectivelyVisible, "The vector logo must remain visible in each title bar theme.");

                await ClickNavigationAsync("NavDiagnostics");
                Button? export = null;
                ContentPresenter? presenter = null;
                await WaitFor(() => (export = page.GetVisualDescendants().OfType<Button>()
                    .SingleOrDefault(button => AutomationProperties.GetName(button) == "导出诊断包")) is not null
                    && (presenter = export.GetVisualDescendants().OfType<ContentPresenter>()
                        .SingleOrDefault(control => control.Name == "PART_ContentPresenter")) is not null,
                    token, $"diagnostics export button ({theme.Name})");
                var states = (IPseudoClasses)export!.Classes;
                states.Add(":pointerover");
                Require(Equals(presenter!.Background, theme.AccentHover) && Equals(presenter.Foreground, Brushes.White),
                    $"Primary buttons must keep a white foreground over the theme's hover color ({theme.Name}).");
                states.Add(":pressed");
                Require(Equals(presenter.Background, theme.AccentPressed) && Equals(presenter.Foreground, Brushes.White),
                    $"Primary buttons must use the theme's pressed color ({theme.Name}).");
                states.Remove(":pressed");
                states.Remove(":pointerover");
                Require(Equals(presenter.Background, theme.Accent),
                    $"Primary buttons must return to the theme's accent color after hover ({theme.Name}).");
                await ClickNavigationAsync("NavSettings");
            }
            await ClickNavigationAsync("SettingsTopology");
            ComboBox? crossingPosition = null;
            await WaitFor(() => (crossingPosition = page.GetVisualDescendants().OfType<ComboBox>()
                .SingleOrDefault(box => AutomationProperties.GetAutomationId(box) == "CrossingPosition")) is not null,
                token, "crossing position selector");
            Require(crossingPosition!.SelectedItem is "按当前坐标" && crossingPosition.Items.Count == 2,
                "The crossing position selector must offer two modes and default to coordinates.");
            Require(Equals(crossingPosition.Foreground, lavender.Ink) && Equals(crossingPosition.BorderBrush, lavender.Line)
                && crossingPosition.CornerRadius == new CornerRadius(8), "The crossing selector must match the active client theme.");
            crossingPosition.IsDropDownOpen = true;
            var popup = crossingPosition.GetVisualDescendants().OfType<Popup>().Single();
            var popupBorder = (Border)popup.Child!;
            await WaitFor(() => popupBorder.GetVisualDescendants().OfType<ComboBoxItem>().Any(item => item.IsSelected),
                token, "themed dropdown items");
            var selected = popupBorder.GetVisualDescendants().OfType<ComboBoxItem>().Single(item => item.IsSelected);
            var selectedPresenter = selected.GetVisualDescendants().OfType<ContentPresenter>()
                .Single(control => control.Name == "PART_ContentPresenter");
            Require(Equals(popupBorder.BorderBrush, lavender.Line) && Equals(selectedPresenter.Background, lavender.AccentSoft)
                && Equals(selectedPresenter.Foreground, lavender.Accent), "The open dropdown and selected option must use client colors.");
            crossingPosition.IsDropDownOpen = false;
            crossingPosition.SelectedIndex = 1;
            await ClickNavigationAsync("SettingsGeneral");
            await ClickNavigationAsync("SettingsTopology");
            await WaitFor(() => page.GetVisualDescendants().OfType<ComboBox>().Any(box => !ReferenceEquals(box, crossingPosition)
                && AutomationProperties.GetAutomationId(box) == "CrossingPosition" && box.SelectedItem is "按屏幕比例"),
                token, "restoring the selected crossing position when returning to settings");
            await CheckConfirmationStyleAsync(window, lavender, token);
            await ClickNavigationAsync("NavConsole");
            await WaitFor(() => page.GetVisualDescendants().OfType<TextBlock>()
                .SingleOrDefault(label => label.Text == "当前控制目标")?.FindAncestorOfType<Border>() is { } summary
                && Equals(summary.Background, lavender.AccentSoft), token, "console summary theme");
        }
        finally { window.Close(); }

        async Task ClickNavigationAsync(string id)
        {
            Button? button = null;
            await WaitFor(() => (button = window.GetVisualDescendants().OfType<Button>()
                .SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == id)) is not null, token, id);
            button!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }
    }

    private static async Task CheckConfirmationStyleAsync(MainWindow owner, ClientTheme theme, CancellationToken token)
    {
        var confirmation = owner.ConfirmAsync("清空本次记录", "清空本次记录？", "确认测试", "清空", "trash", 380);
        var dialog = owner.OwnedWindows.Single();
        try
        {
            Button? close = null;
            await WaitFor(() => (close = dialog.GetVisualDescendants().OfType<Button>()
                .SingleOrDefault(button => AutomationProperties.GetAutomationId(button) == "DialogClose")) is { Content: Geometry },
                token, "client dialog close button");
            Require(Equals(dialog.Background, Brushes.Transparent)
                && dialog.TransparencyLevelHint.Contains(WindowTransparencyLevel.Transparent),
                "The window must allow transparency outside the dialog frame.");
            Require(dialog.Content is Border { Clip: RectangleGeometry clip } frame
                && frame.CornerRadius == new CornerRadius(12) && clip.Rect.Size == frame.Bounds.Size
                && !clip.FillContains(new Point(1, 1))
                && !clip.FillContains(new Point(frame.Bounds.Width - 1, 1))
                && !clip.FillContains(new Point(1, frame.Bounds.Height - 1))
                && !clip.FillContains(new Point(frame.Bounds.Width - 1, frame.Bounds.Height - 1))
                && clip.FillContains(clip.Rect.Center),
                "The dialog frame must clip the header and body to all four rounded corners.");
            Require(dialog.SystemDecorations == SystemDecorations.None
                && Equals(close!.FindAncestorOfType<Border>()?.Background, theme.Header),
                "The dialog must use the client header.");
            if (OperatingSystem.IsWindows())
            {
                Require(dialog.ActualTransparencyLevel == WindowTransparencyLevel.Transparent,
                    "Windows must make the area outside the rounded dialog frame transparent.");
                Require(!IsWindowEnabled(owner.TryGetPlatformHandle()!.Handle), "The confirmation must remain modal.");
            }
            ((IPseudoClasses)close!.Classes).Add(":pointerover");
            Require(Equals(close.Background, theme.Danger) && Equals(close.Foreground, Brushes.White),
                "The dialog close button must share the main window's hover style.");
            close.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(!await confirmation.WaitAsync(token), "Closing the confirmation with its header button must cancel it.");
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }

        var approval = owner.ConfirmAsync("撤销本机信任", "撤销本机信任？", "确认测试", "撤销信任", "key", 500);
        dialog = owner.OwnedWindows.Single();
        try
        {
            Button? approve = null;
            await WaitFor(() => (approve = dialog.GetVisualDescendants().OfType<Button>()
                .SingleOrDefault(button => AutomationProperties.GetName(button) == "撤销信任")) is not null,
                token, "client dialog confirmation button");
            Require(Equals(approve!.Background, theme.Accent), "The dialog confirmation button must use the client accent.");
            approve.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Require(await approval.WaitAsync(token), "The dialog must retain its affirmative result.");
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    private static async Task CheckPageScrollingAsync(CancellationToken token)
    {
        var window = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var page = window.FindControl<ContentControl>("PageHost")!;
            (string Navigation, string Title, string[] Sections)[] modules =
            [
                ("NavConsole", "控制台", ["屏幕布局", "检查器"]),
                ("NavDevices", "设备列表", ["可信设备", "发现的设备", "搜索网段"]),
                ("NavClipboard", "剪贴板", ["本次记录", "同步策略"]),
                ("NavTransfer", "文件传输", ["传输状态", "接收规则"]),
                ("NavSecurity", "安全与配对", ["控制模式", "配对与加密", "权限矩阵", "设备信任"]),
                ("NavSettings", "设置", ["通用", "界面主题"]),
                ("NavDiagnostics", "诊断", ["连接与会话", "交互通道往返", "运行日志", "时间"])
            ];
            foreach (var (navigation, title, sections) in modules)
            {
                Button? button = null;
                await WaitFor(() => (button = window.GetVisualDescendants().OfType<Button>()
                    .SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == navigation)) is not null,
                    token, navigation);
                button!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await WaitFor(() => page.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == title
                    && text.FontSize == 25 && text.Bounds.Height > 0), token, title);
                Require(page.Content is Grid, $"{title} must lay out its content without a page-level ScrollViewer.");
                foreach (string caption in sections.Prepend(title))
                {
                    Require(page.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == caption
                        && !text.GetVisualAncestors().OfType<ScrollViewer>().Any()), $"{caption} must remain outside the scrolling region.");
                }
            }

            var logs = page.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroll => scroll.Content is Border { Child: StackPanel });
            var events = (StackPanel)((Border)logs.Content!).Child!;
            for (int index = 0; index < 64; index++) events.Children.Add(new TextBlock { Text = $"Event {index}" });
            await WaitFor(() => logs.Viewport.Height > 0 && logs.Extent.Height > logs.Viewport.Height,
                token, "bounded runtime log viewport");
            var titleBlock = page.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "运行日志");
            var fixedPosition = titleBlock.TranslatePoint(default, page);
            logs.Offset = new Vector(0, 80);
            await WaitFor(() => logs.Offset.Y > 0, token, "scrolling event rows");
            Require(fixedPosition == titleBlock.TranslatePoint(default, page), "Scrolling event rows must leave the log title in place.");
            Require(page.GetVisualDescendants().OfType<ScrollViewer>().Where(scroll => scroll != logs).All(scroll => scroll.Offset.Y == 0),
                "Scrolling the log must leave neighboring lists in place.");
        }
        finally { window.Close(); }
    }

    private static async Task CheckWindowsResizeAsync(CancellationToken token)
    {
        var window = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var handle = window.TryGetPlatformHandle()!.Handle;
            var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary!;
            var resolution = screen.Bounds.Size;
            var expected = MainWindow.ClientSizeForResolution(resolution);
            bool HasInitialPixelSize() => GetClientRect(handle, out var area) && area.Right == expected.Width && area.Bottom == expected.Height;
            await WaitFor(HasInitialPixelSize, token, "initial client size in physical pixels");
            var scale = window.RenderScaling;
            Require(Math.Abs(window.MinWidth * scale - expected.Width) < 0.001 && Math.Abs(window.MinHeight * scale - expected.Height) < 0.001,
                $"The minimum client size must be {expected} physical pixels.");
            Require(GetWindowRect(handle, out var frame), "Read the native frame dimensions.");
            Require(GetClientRect(handle, out var client), "Read the native client dimensions.");
            int borderWidth = frame.Right - frame.Left - client.Right;
            int borderHeight = frame.Bottom - frame.Top - client.Bottom;

            void CheckDrag(int edge, NativeRect proposed, int width, int height)
            {
                var adjusted = proposed;
                Require(SendMessage(handle, 0x0214, edge, ref adjusted) == 1, $"Resize edge {edge} must be handled.");
                Require(adjusted.Right - adjusted.Left - borderWidth == width
                    && adjusted.Bottom - adjusted.Top - borderHeight == height,
                    $"Resize edge {edge} must keep the client area at the expected 14:9 size.");
                Require((edge is 1 or 4 or 7 ? adjusted.Right == proposed.Right : adjusted.Left == proposed.Left)
                    && (edge is 3 or 4 or 5 ? adjusted.Bottom == proposed.Bottom : adjusted.Top == proposed.Top),
                    $"Resize edge {edge} must keep the opposite edges anchored.");
            }

            CheckDrag(2, frame with { Right = frame.Right + 280 }, expected.Width + 280, expected.Height + 180);
            CheckDrag(3, frame with { Top = frame.Top - 180 }, expected.Width + 280, expected.Height + 180);
            CheckDrag(7, frame with { Left = frame.Left - 280, Bottom = frame.Bottom + 180 }, expected.Width + 280, expected.Height + 180);
            CheckDrag(2, frame with { Right = frame.Right - 100 }, expected.Width, expected.Height);

            var maximize = window.FindControl<Button>("MaximizeButton")!;
            maximize.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => IsZoomed(handle), token, "native maximize");
            var unchanged = frame;
            SendMessage(handle, 0x0214, 2, ref unchanged);
            Require(unchanged.Equals(frame), "The aspect-ratio handler must leave maximized bounds alone.");
            maximize.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !IsZoomed(handle) && HasInitialPixelSize(), token, "restore the original client size");
            Console.WriteLine($"PASS: Windows display {resolution} at {scale:P0} DPI scaling, {expected} initial and minimum client pixels, proportional resize, maximize, and restore.");
        }
        finally { window.Close(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out NativeRect rect);
    [DllImport("user32")] private static extern bool IsZoomed(nint window);
    [DllImport("user32")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, ref NativeRect rect);

    private static async Task CheckClipboardPreviewAsync(CancellationToken token)
    {
        var text = new ClipboardTextPreview(new(default, null, new ClipboardUpdate
            { Text = new TextContent { Utf8Text = "第一行\n第二行\n第三行\n第四行" } }, null), 3)
            { FontSize = 12, MaxLines = 3, TextWrapping = TextWrapping.Wrap };
        text.Measure(new Size(180, 500));
        Require(text.Text == "第一行\n第二行\n第三行......", "A fourth hard line must be represented by six dots.");
        var textWrapped = new ClipboardTextPreview(new(default, null, new ClipboardUpdate
            { Text = new TextContent { Utf8Text = string.Concat(Enumerable.Repeat("Hello 世界 👋 ", 20)) } }, null), 3)
            { FontSize = 12, MaxLines = 3, TextWrapping = TextWrapping.Wrap };
        textWrapped.Measure(new Size(120, 500));
        Require(textWrapped.TextLayout.TextLines.Count == 3 && textWrapped.Text!.EndsWith("......"),
            "A long wrapped preview must be limited to three lines with six dots.");
        string[] names = ["first.pdf", "second.png", "third-report.docx", "fourth-spreadsheet.xlsx", "fifth.zip"];
        string fullList = $"[{string.Join(", ", names)}]";
        var list = new FileListOffer();
        list.Entries.Add(names.Select(name => new FileListOfferEntry { Name = name }));
        var files = new ClipboardTextPreview(new(default, null, new ClipboardUpdate { FileList = list }, null), 2)
            { FontSize = 12, MaxLines = 2, TextWrapping = TextWrapping.Wrap };
        files.Measure(new Size(130, 500));
        Require(files.TextLayout.TextLines.Count <= 2 && files.Text!.StartsWith("[first.pdf")
            && files.Text.EndsWith("......]"), "Files must use a two-line array with complete names and six dots.");
        files.Measure(new Size(900, 500));
        Require(files.Text == fullList, "A wider window must show the complete file array.");

        using var bitmap = new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Premul);
        using var png = new MemoryStream();
        bitmap.Save(png);
        var content = new ImageContent { Width = 4, Height = 4, PngData = Google.Protobuf.ByteString.CopyFrom(png.ToArray()) };
        var images = new ClipboardUpdate { Image = content, AdditionalImages = { content, content } };
        var record = new ClipboardCollaboration.ClipRecord(default, null, images, null);
        var thumbnails = new ClipboardImagePreview(record, Brushes.White, Brushes.Gray, Brushes.Black);
        thumbnails.Measure(new Size(300, 500));
        thumbnails.Arrange(new Rect(0, 0, 300, 68));
        Require(thumbnails.Children[0].Bounds.Width == 120 && thumbnails.Children[1].Bounds.X == 128
            && thumbnails.Children[2].Bounds.Width == 0
            && thumbnails.Children[^1] is TextBlock { Text: "......", IsVisible: true },
            "Thumbnails must remain on one row and reserve space for six dots when another image is hidden.");
        thumbnails.Measure(new Size(410, 500));
        thumbnails.Arrange(new Rect(0, 0, 410, 68));
        Require(thumbnails.Children[2].Bounds.X == 256 && !thumbnails.Children[^1].IsVisible,
            "The overflow marker must disappear once every image fits.");
        thumbnails.Measure(new Size(260, 500));
        thumbnails.Arrange(new Rect(0, 0, 260, 68));
        Require(thumbnails.Children[1].Bounds.Width == 0 && thumbnails.Children[^1].Bounds.Width > 0,
            "Shrinking the preview again must reserve the actual marker width.");

        var firstThumbnail = (Image)((Border)thumbnails.Children[0]).Child!;
        var window = new Window { Width = 450, Height = 240, ShowActivated = false, ShowInTaskbar = false,
            Content = new StackPanel { Children = { text, thumbnails } } };
        window.Show();
        try
        {
            await WaitFor(() => firstThumbnail.Source is Bitmap && text.Text is not null, token, "clipboard preview layout");
            record.Release();
            window.Content = null;
            await WaitFor(() => firstThumbnail.Source is null && text.Text is null, token, "clipboard preview detachment");
        }
        finally { window.Close(); }
    }

    private static void CheckSnapDirections()
    {
        ScreenBounds[] moving = [new(0, 0, 600, 480)];
        ScreenBounds[] fixedScreens = [new(0, 0, 1000, 800)];
        (ScreenPoint Drop, ScreenPoint Expected)[] cases =
        [
            (new(-1200, 80), new(-600, 80)), (new(1520, 80), new(1000, 80)),
            (new(140, -900), new(140, -480)), (new(140, 1450), new(140, 800)),
            (new(1005, 800), new(1000, 752))
        ];
        foreach (var (drop, expected) in cases)
        {
            var snapped = DeviceScreenLayout.Snap(moving, fixedScreens, drop);
            Require(snapped == expected, $"Drop at {drop} should snap to {expected}, got {snapped}.");
        }
    }

    private static async Task CheckGroupDragAsync(CancellationToken token)
    {
        var a = new ScreenGroup(Guid.NewGuid(), "Device A", [new(0, 0, 1000, 800), new(-700, -180, 700, 700)], default, true);
        var b = new ScreenGroup(Guid.NewGuid(), "Device B", [new(0, 0, 600, 480)], new(1150, 50), false);
        (Guid Id, ScreenPoint Offset)? committed = null;
        var canvas = new TopologyPreview([a, b], _ => { }, (id, point) => committed = (id, point), () => { });
        var tile = new ScreenGroupTile(a, true, Brushes.Green, Brushes.Gray);
        canvas.AddGroup(tile, 0);
        canvas.AddGroup(new ScreenGroupTile(b, false, Brushes.Green, Brushes.Gray), 1);
        var window = new Window { Width = 650, Height = 450, Content = canvas, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var mouse = new Pointer(1, PointerType.Mouse, true);
            await WaitFor(() => tile.Bounds.Width > 0, token, "layout of the device group");
            foreach (double x in new[] { 0.2, 0.75 })
            {
                committed = null;
                var initial = tile.Bounds;
                var origin = canvas.TranslatePoint(new Point(initial.X + initial.Width * x,
                    initial.Y + initial.Height * 0.4), window)!.Value;
                await WaitFor(() => window.InputHitTest(origin) == tile, token, "display tile hit testing");
                var moved = origin + new Vector(-22, 38);
                ulong timestamp = (ulong)Environment.TickCount64;
                tile.RaiseEvent(new PointerPressedEventArgs(tile, mouse, window, origin, timestamp,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
                Require(canvas.IsDragging, "Pressing either displayed screen must capture its device group.");
                tile.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, tile, mouse, window, moved, timestamp + 1,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
                await WaitFor(() => tile.Bounds != initial, token, "device group drag preview");
                Require(tile.Bounds.Size == initial.Size, "Dragging must translate the full group at its original scale.");
                tile.RaiseEvent(new PointerReleasedEventArgs(tile, mouse, window, moved, timestamp + 2,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, Avalonia.Input.MouseButton.Left));
                Require(committed is { } position && position.Id == a.Id && position.Offset.X == 150 && position.Offset.Y > 0,
                    "Releasing either screen must snap the entire device to the adjacent device, even when it was dropped too far for the old threshold.");
                await WaitFor(() => tile.Bounds == initial, token, "drag fixture reset");
            }
        }
        finally { window.Close(); }
    }

    private static void Wire(TrustedConnections connections, InputCollaboration input, ClipboardCollaboration clipboard,
        Action<Envelope>? observe = null, Action<Envelope>? processed = null,
        Func<Envelope, CancellationToken, Task>? beforeDispatch = null)
    {
        connections.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            input.ConnectionsChanged();
            clipboard.ConnectionsChanged();
        });
        connections.Received += async (channel, envelope, token) =>
        {
            if (beforeDispatch is not null) await beforeDispatch(envelope, token);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (token.IsCancellationRequested) return;
                observe?.Invoke(envelope);
                if (channel.Kind == ConnectionKind.Interactive) input.Receive(channel, envelope);
                else await clipboard.ReceiveAsync(channel, envelope, token);
                processed?.Invoke(envelope);
            });
        };
    }

    private static async Task WaitFor(Func<bool> condition, CancellationToken token, string stage, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(8));
        try { while (!condition()) await Task.Delay(20, deadline.Token); }
        catch (OperationCanceledException error) { throw new InvalidOperationException($"Timed out during {stage}.", error); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeInput : INativeInput
    {
        private Func<PhysicalInput, bool>? _capture;
        public HashSet<int> Keys { get; } = [];
        public HashSet<int> Buttons { get; } = [];
        public int KeyReleases { get; private set; }
        public ScreenPoint Cursor { get; private set; }
        public bool Available { get; set; } = true;
        public int UnsupportedKey { get; init; }
        public bool Enable(Func<PhysicalInput, bool> capture) { _capture = capture; return Available; }
        public bool Move(ScreenPoint point) { Cursor = point; return true; }
        public bool SupportsKey(int usage) => usage != UnsupportedKey;
        public bool Key(int usage, bool down)
        {
            if (!SupportsKey(usage)) return false;
            if (down) Keys.Add(usage);
            else if (Keys.Remove(usage)) KeyReleases++;
            return true;
        }
        public bool Button(int button, bool down) { if (down) Buttons.Add(button); else Buttons.Remove(button); return true; }
        public bool Wheel(int amount, bool horizontal) => true;
        public bool Physical(PhysicalInput input)
        {
            if (_capture?.Invoke(input) == true) return true;
            if (input.Kind == InputKind.Move) Cursor = new(input.X, input.Y);
            return false;
        }
        public void Dispose() => _capture = null;
    }

    private sealed class FakeClipboard : IClipboardPort
    {
        private string[] _paths = [];
        private ClipboardUpdate? _image;
        private string? _delayedText;
        public long? ReadRevision() => Revision;
        public long Revision { get; private set; }
        public string? Text { get; private set; }
        public string[] Paths => _paths;
        public int[] ImageWidths => _image is null ? [] : ClipboardCollaboration.Images(_image).Select(item => (int)item.Width).ToArray();

        public Task<ClipboardData> ReadAsync()
        {
            if (_delayedText is { } delayed)
            {
                _delayedText = null;
                Set(delayed, null, []);
            }
            return Task.FromResult(new ClipboardData(_paths, Text, ImageSequence: _image?.Clone()));
        }

        public void CopyDelayedText(string text) => _delayedText = text;

        public Task SetTextAsync(string text)
        {
            Set(text, null, []);
            return Task.CompletedTask;
        }

        public Task SetImagesAsync(Bitmap[] images, ClipboardUpdate content)
        {
            Set(null, content, []);
            return Task.CompletedTask;
        }

        public void CopyImages(params Bitmap[] images)
        {
            var content = new ClipboardUpdate { ContentType = ClipboardContentType.ClipboardContentImage };
            foreach (var image in images)
            {
                using var png = new MemoryStream();
                image.Save(png);
                var item = new ImageContent { Width = (uint)image.PixelSize.Width, Height = (uint)image.PixelSize.Height,
                    PngData = Google.Protobuf.ByteString.CopyFrom(png.ToArray()) };
                if (content.Image is null) content.Image = item;
                else content.AdditionalImages.Add(item);
            }
            Set(null, content, []);
        }

        public Task SetFilesAsync(string[] paths)
        {
            CopyFiles(paths);
            return Task.CompletedTask;
        }

        public void CopyFiles(params string[] paths) => Set(null, null, paths);

        private void Set(string? text, ClipboardUpdate? image, string[] paths)
        {
            Text = text;
            _image = image;
            _paths = paths;
            Revision++;
        }
    }
}

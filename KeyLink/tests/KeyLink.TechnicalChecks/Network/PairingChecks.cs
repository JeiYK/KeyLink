using System.Net;
using Google.Protobuf;
using KeyLink.Core;
using KeyLink.Network;
using KeyLink.Protocol.V2;
using KeyLink.Storage;

internal static class PairingChecks
{
    public static async Task RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("keylink-pairing-").FullName;
        try
        {
            await CheckPairingAsync(root);
            Console.WriteLine("PASS: one-way discovery pairing, incoming acceptance, matching SAS, dual confirmation, rejection, cancellation, and persisted pins.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckPairingAsync(string root)
    {
        string aPath = Path.Combine(root, "a", "keylink.db");
        string bPath = Path.Combine(root, "b", "keylink.db");
        var aStore = new NodeStore(aPath);
        var bStore = new NodeStore(bPath);
        LocalNode a = aStore.Initialize() with { Name = "Device A" };
        LocalNode b = bStore.Initialize() with { Name = "Device B" };
        bool accept = false;
        TaskCompletionSource<PairingOutcome> inboundResult = NewResult();
        var bAsked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowBConfirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        int promptCount = 0;
        await using var receiver = new PairingService(LoadIdentity(b, bPath), bStore.FindPeer, bStore.SavePairedPeer,
            (prompt, ct) =>
            {
                Interlocked.Increment(ref promptCount);
                Require(prompt.Name == a.Name, "B must learn A's name through TLS without discovering it.");
                if (prompt.Code is null) return Task.FromResult(accept);
                bAsked.TrySetResult(prompt.Code);
                return allowBConfirm.Task.WaitAsync(ct);
            }, outcome =>
            {
                inboundResult.TrySetResult(outcome);
                return Task.CompletedTask;
            }, port: 0, enableCollaboration: true, revokePeer: bStore.RevokePeer);
        await using var sender = new PairingService(LoadIdentity(a, aPath), aStore.FindPeer, aStore.SavePairedPeer,
            (_, _) => throw new InvalidOperationException("A should not receive an incoming prompt."),
            _ => Task.CompletedTask, port: 0, enableCollaboration: true, revokePeer: aStore.RevokePeer);

        var discovered = new DiscoveredDevice(b.Id, b.Name, Platform.Windows, IPAddress.Loopback, receiver.Port, true);
        Task<bool> Approve(PairingPrompt _, CancellationToken __) => Task.FromResult(true);
        var invalidPin = new TrustedPeer(b.Id, b.Name, false, "", new string('0', 64), "", "",
            IPAddress.Loopback.ToString(), receiver.Port);
        sender.Connections!.Update([invalidPin], [discovered]);
        await Task.Delay(2_500, token);
        Require(sender.Connections.GetChannel(b.Id) is null && receiver.Connections!.GetChannel(a.Id) is null,
            "A discovered endpoint with no matching pin must not become an authenticated channel.");
        var wrong = discovered with { Id = Guid.CreateVersion7() };
        Require(await sender.PairAsync(wrong, Approve, token) == PairingOutcome.IdentityMismatch,
            "Discovery identity must match the TLS device certificate.");

        var rejected = await sender.PairAsync(discovered, Approve, token);
        Require(rejected == PairingOutcome.Rejected && await inboundResult.Task.WaitAsync(token) == PairingOutcome.Rejected,
            $"B's refusal must reach A ({rejected}).");
        Require(aStore.FindPeer(b.Id) is null && bStore.FindPeer(a.Id) is null, "Rejected pairing must not persist.");

        inboundResult = NewResult();
        accept = true;
        var cancelled = await sender.PairAsync(discovered, (_, _) => Task.FromResult(false), token);
        Require(cancelled == PairingOutcome.Cancelled && await inboundResult.Task.WaitAsync(token) == PairingOutcome.Cancelled,
            $"A's cancel must close B's confirmation prompt ({cancelled}).");
        Require(aStore.FindPeer(b.Id) is null && bStore.FindPeer(a.Id) is null, "Cancelled pairing must not persist.");

        inboundResult = NewResult();
        bAsked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aAsked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var paired = sender.PairAsync(discovered, (prompt, _) =>
        {
            Require(prompt.Name == b.Name, "A must show B's identity.");
            aAsked.TrySetResult(prompt.Code!);
            return Task.FromResult(true);
        }, token);
        string codeA = await aAsked.Task.WaitAsync(token);
        string codeB = await bAsked.Task.WaitAsync(token);
        Require(codeA == codeB && codeA.Length == 7 && codeA[3] == ' ' && codeA.Count(char.IsAsciiDigit) == 6,
            "Both devices must display the same six-digit code.");
        Require(aStore.FindPeer(b.Id) is null && bStore.FindPeer(a.Id) is null, "One confirmation must not save trust.");
        allowBConfirm.SetResult(true);
        Require(await paired == PairingOutcome.Success && await inboundResult.Task.WaitAsync(token) == PairingOutcome.Success,
            "Both sides must finish pairing.");

        var aPeer = new NodeStore(aPath).ListTrustedPeers().Single();
        var bPeer = new NodeStore(bPath).ListTrustedPeers().Single();
        using var reloadedB = LoadIdentity(b, bPath);
        Require(aPeer.Id == b.Id && bPeer.Id == a.Id && aPeer.Fingerprint == Convert.ToHexStringLower(reloadedB.Fingerprint.Span)
                && aPeer.AllowClipboard && aPeer.AllowFiles && !aPeer.AutoAcceptFiles,
            "Both peers and the same certificate must survive reloading with default permissions.");

        await CheckCollaborationAsync(sender.Connections!, receiver.Connections!, aPeer, bPeer, discovered, token);
        receiver.Connections!.Update([bPeer], []);
        while (sender.Connections.GetChannel(b.Id, ConnectionKind.Bulk) is null) await Task.Delay(25, token);
        int promptsBeforeRevocation = Volatile.Read(ref promptCount);
        Require(await sender.RevokeTrustAsync(aPeer), "The online peer must confirm the stored revocation.");
        Require(aStore.FindPeer(b.Id) is { IsRevoked: true } && bStore.FindPeer(a.Id) is { IsRevoked: true }
            && aStore.ListTrustedPeers().Length == 0 && bStore.ListTrustedPeers().Length == 0
            && sender.Connections.GetChannel(b.Id) is null && sender.Connections.GetChannel(b.Id, ConnectionKind.Bulk) is null
            && receiver.Connections.GetChannel(a.Id) is null && receiver.Connections.GetChannel(a.Id, ConnectionKind.Bulk) is null,
            "Revocation must remove trust and disconnect both kinds of channels on both devices.");
        await Task.Delay(2200, token);
        Require(Volatile.Read(ref promptCount) == promptsBeforeRevocation && sender.Connections.GetChannel(b.Id) is null,
            "Revocation must not prompt for pairing or reconnect.");

        inboundResult = NewResult();
        Require(await sender.PairAsync(discovered, Approve, token) == PairingOutcome.Success
            && await inboundResult.Task.WaitAsync(token) == PairingOutcome.Success
            && aStore.FindPeer(b.Id) is { IsRevoked: false } && bStore.FindPeer(a.Id) is { IsRevoked: false },
            "A new manual pairing must restore trust only after approval.");
        await receiver.DisposeAsync();
        Require(!await sender.RevokeTrustAsync(aStore.FindPeer(b.Id)!) && aStore.FindPeer(b.Id) is { IsRevoked: true }
            && bStore.FindPeer(a.Id) is { IsRevoked: false }, "Revoking an offline device must block local trust immediately.");
        await using var restarted = new PairingService(LoadIdentity(b, bPath), bStore.FindPeer, bStore.SavePairedPeer,
            (_, _) => throw new InvalidOperationException("Reconnecting after revocation must not show a pairing prompt."),
            _ => Task.CompletedTask, port: 0, enableCollaboration: true, revokePeer: bStore.RevokePeer);
        var aLocation = new DiscoveredDevice(a.Id, a.Name, Platform.Windows, IPAddress.Loopback, sender.Port, true);
        restarted.Connections!.Update(bStore.ListTrustedPeers(), [aLocation]);
        while (bStore.FindPeer(a.Id) is { IsRevoked: false }) await Task.Delay(25, token);
        Require(restarted.Connections.GetChannel(a.Id) is null, "The offline peer must receive revocation before regaining access.");
        Console.WriteLine("PASS: bilateral trust revocation, offline revocation delivery, and explicit re-pairing without a revocation prompt.");
    }

    private static async Task CheckCollaborationAsync(TrustedConnections a, TrustedConnections b,
        TrustedPeer aPeer, TrustedPeer bPeer, DiscoveredDevice discovered, CancellationToken token)
    {
        var aReceived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bReceived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Received += (channel, frame, _) =>
        {
            if (channel.Kind == ConnectionKind.Bulk && frame.ClipboardUpdate?.Image is { } image)
                aReceived.TrySetResult(image.PngData.Length);
            return Task.CompletedTask;
        };
        b.Received += (channel, frame, _) =>
        {
            if (channel.Kind == ConnectionKind.Bulk && frame.ClipboardUpdate?.Image is { } image)
                bReceived.TrySetResult(image.PngData.Length);
            if (channel.Kind == ConnectionKind.Interactive && frame.InputBatch is { } input)
                inputReceived.TrySetResult(input.FirstSequence == 1);
            return Task.CompletedTask;
        };
        a.Update([aPeer], [discovered]);
        b.Update([bPeer], []);
        while (a.GetChannel(aPeer.Id, ConnectionKind.Bulk) is null || b.GetChannel(bPeer.Id, ConnectionKind.Bulk) is null)
            await Task.Delay(50, token);

        const int size = 8 * 1024 * 1024;
        var payload = ByteString.CopyFrom(new byte[size]);
        Envelope ImageFrame() => new() { ClipboardUpdate = new ClipboardUpdate { Image = new ImageContent { PngData = payload } } };
        var leftBulk = a.GetChannel(aPeer.Id, ConnectionKind.Bulk)!;
        var rightBulk = b.GetChannel(bPeer.Id, ConnectionKind.Bulk)!;
        Require(leftBulk.Send(ImageFrame()) && rightBulk.Send(ImageFrame()), "Both peers must be able to send on the same bulk connection.");
        Require(a.GetChannel(aPeer.Id)!.Send(new Envelope { InputBatch = new InputBatch { FirstSequence = 1 } }),
            "The source must be able to issue input while the bulk connection is busy.");
        Require(await inputReceived.Task.WaitAsync(token), "Input must reach the undiscoving peer on the interactive connection.");
        Require(await aReceived.Task.WaitAsync(token) == size && await bReceived.Task.WaitAsync(token) == size,
            "Two maximum-size clipboard frames must make progress in both directions.");
        b.Update([], []);
        while (a.GetChannel(aPeer.Id) is not null || a.GetChannel(aPeer.Id, ConnectionKind.Bulk) is not null)
            await Task.Delay(50, token);
        Require(b.GetChannel(bPeer.Id) is null && b.GetChannel(bPeer.Id, ConnectionKind.Bulk) is null,
            "Trust withdrawal must close both channels.");
        Console.WriteLine("PASS: pinned TLS collaboration with one-way discovery, concurrent bulk and input traffic, and disconnection on trust withdrawal.");
    }

    private static PairingIdentity LoadIdentity(LocalNode node, string path) =>
        PairingIdentity.Load(node, create => PairingKeyStore.LoadOrCreate(path, node.Id, create));

    private static TaskCompletionSource<PairingOutcome> NewResult() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

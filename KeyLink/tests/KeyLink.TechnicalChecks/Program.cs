if (args is ["--self-contained-smoke", var executable])
{
    await SingleFileChecks.RunAsync(executable);
    return;
}

if (args is ["--discovery-lan"])
{
    await DiscoveryChecks.RunLanAsync();
    return;
}

if (args is ["--discovery-subnets"])
{
    await DiscoveryChecks.RunSubnetAsync();
    return;
}

if (args is ["--collaboration-desktop"])
{
    await DesktopCollaborationChecks.RunAsync();
    return;
}

await StorageChecks.RunAsync();
await DiscoveryChecks.RunAsync();
await PairingChecks.RunAsync();
DiagnosticChecks.Run();
PreferencesChecks.Run();

TopologyChecks.Run();
await TlsCheck.RunAsync();

using System.Security.Cryptography;
using CallJot.Plugins;

namespace CallJot.Tests;

[TestClass]
public class HostUpdateTests
{
    private static readonly Version Next = new(Updates.Current.Major + 1, 0, 0);
    private const string SlimPortable = "CallJot-Slim" + "-win-x64.zip";
    private static ReleaseAsset Package(string name) => new(name, 1024, new string('a', 64), "x64");

    [TestMethod]
    [DataRow(true, true, "CallJot-Setup-win-x64.exe")]
    [DataRow(true, false, "CallJot-Slim-Setup-win-x64.exe")]
    [DataRow(false, true, "CallJot-win-x64.zip")]
    [DataRow(false, false, SlimPortable)]
    public void SelectsOnlyCurrentInstallModeAndRuntime(bool installed, bool bundled, string expected)
    {
        var release = new ReleaseIndex(Next, "", [Package("CallJot.AI.zip"), Package(SlimPortable),
            Package("CallJot-Setup-win-x64.exe"), Package("CallJot-win-x64.zip"), Package("CallJot-Slim-Setup-win-x64.exe")]);
        var installation = new HostInstallation(installed, bundled);
        Assert.AreEqual(expected, installation.Choose(release).Name);
        var missing = release with { Assets = release.Assets.Where(a => a.Name != expected).ToArray() };
        Assert.ThrowsExactly<InvalidDataException>(() => installation.Choose(missing));
    }

    [TestMethod]
    public void PortableCopyBesideRegisteredInstallStaysPortable()
    {
        const string path = @"C:\Apps & Tools\声笺\";
        Assert.IsTrue(HostInstallation.SameFolder(path, @"c:\APPS & TOOLS\声笺"));
        Assert.IsFalse(HostInstallation.SameFolder(path, @"C:\Apps & Tools\声笺-old"));
        Assert.IsFalse(HostInstallation.SameFolder(path, null));
        Assert.IsFalse(HostInstallation.SameFolder(path, @".\声笺"));
    }

    [TestMethod]
    public void RefusesAmbiguousWrongArchitectureAndNonUpgradeAssets()
    {
        var setup = Package("CallJot-Setup-win-x64.exe");
        var installation = new HostInstallation(true, true);
        foreach (var assets in new ReleaseAsset[][] { [setup, setup], [setup with { Architecture = "arm64" }],
            [setup with { PluginVersion = Next }], [setup with { Name = "../" + setup.Name }] })
            Assert.ThrowsExactly<InvalidDataException>(() => installation.Choose(new(Next, "", assets)));
        Assert.ThrowsExactly<InvalidDataException>(() => installation.Choose(new(Updates.Current, "", [setup])));
        Assert.ThrowsExactly<InvalidDataException>(() => installation.Choose(new(new Version(0, 0, 0), "", [setup])));
    }

    [TestMethod]
    public async Task ChangedBytesAfterDownloadAreRejectedAndVerifiedPackageCannotBeRewritten()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            byte[] data = [1, 2, 3, 4];
            var asset = new ReleaseAsset("CallJot-win-x64.zip", data.Length, Convert.ToHexString(SHA256.HashData(data)), "x64");
            string file = Path.Combine(folder.FullName, asset.Name);
            File.WriteAllBytes(file, [1, 2, 3, 5]);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => HostUpdate.LockVerifiedAsync(file, asset, default));
            File.WriteAllBytes(file, data);
            await using var verified = await HostUpdate.LockVerifiedAsync(file, asset, default);
            Assert.ThrowsExactly<IOException>(() => File.WriteAllBytes(file, [0]));
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public void SpecialCharactersInLocalPathsStayOutOfTheCommandLine()
    {
        const string folder = @"C:\录制 & 软件\O'Brien $env:TEMP\[声笺]";
        string package = Path.Combine(folder, "CallJot-Setup-win-x64.exe");
        var worker = HostUpdate.WorkerStartInfo(folder, package, Path.Combine(folder, "result.txt"));
        Assert.IsFalse(worker.UseShellExecute);
        Assert.IsFalse(worker.ArgumentList.Any(argument => argument.Contains(folder, StringComparison.Ordinal)));
        Assert.AreEqual(folder, worker.Environment["CALLJOT_HOME"]);
        Assert.AreEqual(package, worker.Environment["CALLJOT_PACKAGE"]);
    }

    [TestMethod]
    public async Task BusyInstallCanBeCanceledBeforeExit()
    {
        using var cancel = new CancellationTokenSource();
        bool waiting = false;
        var pending = HostUpdate.WaitForIdleAsync(() => true, () => waiting = true, cancel.Token);
        Assert.IsTrue(waiting);
        Assert.IsFalse(pending.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
    }

    [TestMethod]
    public void ResultsAreBoundToInstallationAndActualRunningVersion()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var receipt = HostUpdate.ReceiptPath(@"C:\Programs\CallJot\", folder.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
            File.WriteAllText(receipt, Next.ToString());
            var other = HostUpdate.ReceiptPath(@"C:\Portable\CallJot", folder.FullName);
            Assert.IsNull(HostUpdate.TakeResult(other, Next));
            Assert.IsFalse(HostUpdate.TakeResult(receipt, Updates.Current)!.Value.Success);
            Assert.IsNull(HostUpdate.TakeResult(receipt, Next));
            File.WriteAllText(receipt, Next + "\n安装失败");
            Assert.IsFalse(HostUpdate.TakeResult(receipt, Next)!.Value.Success);
            File.WriteAllText(receipt, Next.ToString());
            Assert.IsTrue(HostUpdate.TakeResult(HostUpdate.ReceiptPath(@"c:\programs\calljot", folder.FullName), Next)!.Value.Success);
        }
        finally { folder.Delete(true); }
    }
}

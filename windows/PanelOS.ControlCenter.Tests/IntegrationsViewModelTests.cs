using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelOS.ControlCenter.Services;
using PanelOS.ControlCenter.ViewModels;
using PanelOS.Windows.Management;

namespace PanelOS.ControlCenter.Tests;

[TestClass]
public sealed class IntegrationsViewModelTests
{
    private sealed class Admin : ILocalIntegrationAdmin
    {
        internal readonly List<LocalIntegrationAdminRequest> Requests = [];
        internal LocalIntegrationAdminResult Result = new(false, 8777, "disabled", null, 0, null, 0, 60);
        public Task<LocalIntegrationAdminResult> SendAsync(LocalIntegrationAdminRequest request, CancellationToken token = default)
        { Requests.Add(request); return Task.FromResult(Result); }
    }
    private sealed class Confirmation : IConfirmationService
    {
        internal bool Answer;
        public bool Confirm(string title, string message) => Answer;
    }
    private sealed class Clipboard : IClipboardService
    {
        internal string? Text;
        public void SetText(string text) => Text = text;
    }

    [TestMethod]
    public async Task SecurityReviewKeepsProcessGateDisabledAndSendsNothing()
    {
        using var fixture = new Fixture();
        await fixture.Model.RefreshAsync(CancellationToken.None);
        Assert.IsFalse(fixture.Model.ToggleProcessesCommand.CanExecute(null));
        await fixture.Model.ToggleProcessesCommand.ExecuteAsync(CancellationToken.None);
        Assert.AreEqual(1, fixture.Admin.Requests.Count);
        Assert.AreEqual("status", fixture.Admin.Requests.Single().Action);
        StringAssert.Contains(fixture.Model.ProcessReason, "revisão");
    }

    [TestMethod]
    public async Task KeyIsShownOnlyAfterRotateAndNeverEntersAnExample()
    {
        using var fixture = new Fixture();
        await fixture.Model.RefreshAsync(CancellationToken.None);
        fixture.Admin.Result = fixture.Admin.Result with { KeySuffix = "fake", KeyGeneration = 1, OneTimeKey = "panelos_example_test_only" };
        await fixture.Model.RotateKeyCommand.ExecuteAsync(CancellationToken.None);
        Assert.IsTrue(fixture.Model.HasOneTimeKey);
        fixture.Model.CopyKeyCommand.Execute(null);
        Assert.AreEqual("panelos_example_test_only", fixture.Clipboard.Text);
        fixture.Model.CopyExampleCommand.Execute(null);
        StringAssert.Contains(fixture.Clipboard.Text!, "<chave>");
        Assert.IsFalse(fixture.Clipboard.Text!.Contains("panelos_example_test_only", StringComparison.Ordinal));
        fixture.Model.ClearSensitive();
        Assert.IsNull(fixture.Model.OneTimeKey);
        Assert.IsFalse(fixture.Model.CopyKeyCommand.CanExecute(null));
    }

    [TestMethod]
    public async Task DecliningRotationDoesNotInvalidateTheKey()
    {
        using var fixture = new Fixture();
        fixture.Admin.Result = fixture.Admin.Result with { KeySuffix = "fake" };
        await fixture.Model.RefreshAsync(CancellationToken.None);
        await fixture.Model.RotateKeyCommand.ExecuteAsync(CancellationToken.None);
        Assert.AreEqual(1, fixture.Admin.Requests.Count);
    }

    [TestMethod]
    public void InstallPreviewAndCancelDoNotWriteTheSettingsFile()
    {
        using var fixture = new Fixture();
        fixture.Model.PreviewInstallCommand.Execute(null);
        Assert.IsTrue(fixture.Model.DialogOpen);
        StringAssert.Contains(fixture.Model.PreviewText, "PermissionRequest");
        Assert.IsFalse(File.Exists(fixture.Settings));
        fixture.Model.CancelHookCommand.Execute(null);
        Assert.IsFalse(fixture.Model.DialogOpen);
        Assert.IsFalse(File.Exists(fixture.Settings));
        Assert.AreEqual("", fixture.Model.PreviewText);
    }

    [TestMethod]
    public void ConfirmWritesExactlyTheReviewedPreviewOnlyInTheTemporaryFixture()
    {
        using var fixture = new Fixture();
        fixture.Model.PreviewInstallCommand.Execute(null);
        var preview = fixture.Model.PreviewText;
        fixture.Model.ConfirmHookCommand.Execute(null);
        Assert.AreEqual(preview, File.ReadAllText(fixture.Settings));
        Assert.IsFalse(fixture.Model.DialogOpen);
        Assert.AreEqual("Instalado", fixture.Model.HookStatus);
        Assert.IsTrue(File.Exists(fixture.Model.Backup));
        fixture.Model.PreviewRemovalCommand.Execute(null);
        fixture.Model.ConfirmHookCommand.Execute(null);
        Assert.IsFalse(File.Exists(fixture.Settings));
    }

    [TestMethod]
    public void PreviewShowsTheStableFolderAndEveryFileWithItsHashBeforeWriting()
    {
        using var fixture = new Fixture();
        fixture.Model.PreviewInstallCommand.Execute(null);
        StringAssert.Contains(fixture.Model.DialogBody, fixture.Stable);
        StringAssert.Contains(fixture.Model.DialogBody, "aparecem na tela do tablet");
        StringAssert.Contains(fixture.Model.DialogBody, "senhas ou tokens");
        Assert.IsTrue(fixture.Model.HasPreviewFiles);
        var lines = fixture.Model.PreviewFilesText.Split('\n');
        Assert.AreEqual(4, lines.Length);
        foreach (var line in lines) StringAssert.Matches(line, new System.Text.RegularExpressions.Regex(@"^PanelOS\.ClaudeHook\S* +[0-9A-F]{64} +\d+ bytes$"));
        StringAssert.Contains(fixture.Model.PreviewText, fixture.Stable.Replace("\\", "\\\\"));
        Assert.IsFalse(Directory.Exists(fixture.Stable));
        Assert.IsFalse(File.Exists(fixture.Settings));
        fixture.Model.CancelHookCommand.Execute(null);
        Assert.IsFalse(fixture.Model.HasPreviewFiles);
    }

    [TestMethod]
    public async Task OutdatedAndChangedHookFilesAreReportedWithWhatToDo()
    {
        using var fixture = new Fixture();
        fixture.Model.PreviewInstallCommand.Execute(null);
        fixture.Model.ConfirmHookCommand.Execute(null);
        Assert.AreEqual("Instalado", fixture.Model.HookStatus);
        File.AppendAllText(fixture.Settings, "\n");
        await fixture.Model.RefreshAsync(CancellationToken.None);
        StringAssert.Contains(fixture.Model.HookStatus, "configurações alterado");
        File.AppendAllText(Path.Combine(fixture.Stable, "PanelOS.ClaudeHook.dll"), "changed fixture");
        await fixture.Model.RefreshAsync(CancellationToken.None);
        StringAssert.Contains(fixture.Model.HookStatus, "hook alterado");
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(fixture.Stable)!, "build", "PanelOS.ClaudeHook.exe"), "new fixture build");
        await fixture.Model.RefreshAsync(CancellationToken.None);
        StringAssert.Contains(fixture.Model.HookStatus, "desatualizado");
        StringAssert.Contains(fixture.Model.HookStatus, "remova e instale de novo");
    }

    [TestMethod]
    public void MissingHookFilesStopThePreviewWithoutWriting()
    {
        using var fixture = new Fixture();
        File.Delete(Path.Combine(Path.GetDirectoryName(fixture.Stable)!, "build", "PanelOS.ClaudeHook.dll"));
        fixture.Model.PreviewInstallCommand.Execute(null);
        Assert.IsFalse(fixture.Model.DialogOpen);
        StringAssert.Contains(fixture.Model.Outcome, "Faltam arquivos do hook");
        Assert.IsFalse(File.Exists(fixture.Settings));
    }

    [TestMethod]
    public void QuotaReadingIsTurnedOnOnlyAfterTheReviewedPreviewAndOffLeavesNothing()
    {
        using var fixture = new Fixture();
        fixture.Model.PreviewUsageOnCommand.Execute(null);
        Assert.AreEqual("Ligar", fixture.Model.DialogAction);
        StringAssert.Contains(fixture.Model.DialogBody, fixture.StableUsage);
        StringAssert.Contains(fixture.Model.DialogBody, "nenhum login");
        StringAssert.Contains(fixture.Model.DialogBody, "terminal");
        StringAssert.Contains(fixture.Model.PreviewText, "statusLine");
        Assert.IsTrue(fixture.Model.HasPreviewFiles);
        Assert.IsFalse(File.Exists(fixture.Settings));
        Assert.IsFalse(Directory.Exists(fixture.StableUsage));
        fixture.Model.CancelHookCommand.Execute(null);
        Assert.IsFalse(File.Exists(fixture.Settings));

        fixture.Model.PreviewUsageOnCommand.Execute(null);
        var preview = fixture.Model.PreviewText;
        fixture.Model.ConfirmHookCommand.Execute(null);
        Assert.AreEqual(preview, File.ReadAllText(fixture.Settings));
        Assert.AreEqual("Ligado", fixture.Model.UsageStatus);
        Assert.AreEqual("Desligado", fixture.Model.HookStatus);
        Assert.IsFalse(fixture.Model.PreviewUsageOnCommand.CanExecute(null));

        fixture.Model.PreviewUsageOffCommand.Execute(null);
        Assert.AreEqual("Desligar", fixture.Model.DialogAction);
        using (File.Open(Path.Combine(fixture.StableUsage, "usage.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            fixture.Model.ConfirmHookCommand.Execute(null);
        StringAssert.Contains(fixture.Model.Outcome, "Não foi possível concluir o desligamento");
        Assert.AreEqual("Ligado", fixture.Model.UsageStatus);
        Assert.AreEqual(preview, File.ReadAllText(fixture.Settings));
        fixture.Model.ConfirmHookCommand.Execute(null);
        Assert.AreEqual("Desligado", fixture.Model.UsageStatus);
        Assert.IsFalse(File.Exists(fixture.Settings));
        Assert.IsFalse(Directory.Exists(fixture.StableUsage));
    }

    [TestMethod]
    public void UnusualSettingsFileIsExplainedInTheCardAndNothingIsWritten()
    {
        using var fixture = new Fixture();
        foreach (var text in new[] { "[]", "{\"a\":1,\"a\":2}", new string(' ', 1024 * 1024 + 1) })
        {
            File.WriteAllText(fixture.Settings, text);
            foreach (var command in new[] { fixture.Model.PreviewUsageOnCommand, fixture.Model.PreviewInstallCommand })
            {
                command.Execute(null);
                StringAssert.Contains(fixture.Model.Outcome, "Nada foi gravado");
                Assert.IsFalse(fixture.Model.DialogOpen);
            }
            Assert.AreEqual(text, File.ReadAllText(fixture.Settings));
        }
    }

    [TestMethod]
    public void QuotaReadingNeverReplacesTheUsersOwnStatusLine()
    {
        using var fixture = new Fixture();
        const string own = "{\"statusLine\":{\"type\":\"command\",\"command\":\"mine\"}}";
        File.WriteAllText(fixture.Settings, own);
        fixture.Model.PreviewUsageOnCommand.Execute(null);
        Assert.IsFalse(fixture.Model.DialogOpen);
        StringAssert.Contains(fixture.Model.Outcome, "já tem uma linha de status");
        Assert.AreEqual(own, File.ReadAllText(fixture.Settings));
    }

    [TestMethod]
    public async Task HomelabTokenIsSentOnceAndEmptiedOnlyWhenItWorked()
    {
        using var fixture = new Fixture();
        await fixture.Model.RefreshAsync(CancellationToken.None);
        await fixture.Model.ConnectHomelabCommand.ExecuteAsync(CancellationToken.None);
        Assert.AreEqual(1, fixture.Admin.Requests.Count, "No token, nothing to send");
        fixture.Model.HomelabAddress = "https://100.64.0.1:9443";
        fixture.Model.HomelabToken = "cpz_fictional_token_for_tests";
        fixture.Admin.Result = fixture.Admin.Result with { Error = "homelab_unreachable" };
        await fixture.Model.ConnectHomelabCommand.ExecuteAsync(CancellationToken.None);
        Assert.AreEqual("cpz_fictional_token_for_tests", fixture.Model.HomelabToken);
        StringAssert.Contains(fixture.Model.Outcome, "Nada foi salvo");
        Assert.IsFalse(fixture.Model.DisconnectHomelabCommand.CanExecute(null));
        fixture.Admin.Result = fixture.Admin.Result with { Error = null, HomelabState = "ready", HomelabAddress = "https://100.64.0.1:9443/" };
        await fixture.Model.ConnectHomelabCommand.ExecuteAsync(CancellationToken.None);
        var sent = fixture.Admin.Requests[^1];
        Assert.AreEqual("cpz_fictional_token_for_tests", sent.Token);
        Assert.IsFalse(sent.ToString().Contains("cpz_", StringComparison.Ordinal));
        Assert.AreEqual("", fixture.Model.HomelabToken);
        Assert.AreEqual("https://100.64.0.1:9443/", fixture.Model.HomelabAddress);
        Assert.AreEqual(PanelStatusLevel.Good, fixture.Model.HomelabLevel);
        await fixture.Model.DisconnectHomelabCommand.ExecuteAsync(CancellationToken.None);
        Assert.AreEqual("homelab.connect", fixture.Admin.Requests[^1].Action, "Declined");
        fixture.Confirmation.Answer = true;
        await fixture.Model.DisconnectHomelabCommand.ExecuteAsync(CancellationToken.None);
        Assert.AreEqual("homelab.disconnect", fixture.Admin.Requests[^1].Action);
    }

    [TestMethod]
    public async Task HomelabRefreshNeverErasesWhatIsBeingTyped()
    {
        using var fixture = new Fixture();
        fixture.Admin.Result = fixture.Admin.Result with { HomelabRepositories = ["owner/one"] };
        await fixture.Model.RefreshAsync(CancellationToken.None);
        Assert.AreEqual("owner/one", fixture.Model.HomelabRepositories);
        fixture.Model.HomelabRepositories = "owner/one\r\nowner/tw";
        fixture.Model.HomelabAddress = "https://100.";
        await fixture.Model.RefreshAsync(CancellationToken.None);
        Assert.AreEqual("owner/one\r\nowner/tw", fixture.Model.HomelabRepositories);
        Assert.AreEqual("https://100.", fixture.Model.HomelabAddress);
        await fixture.Model.ApplyRepositoriesCommand.ExecuteAsync(CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "owner/one", "owner/tw" }, fixture.Admin.Requests[^1].Repositories!.ToArray());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "panelos-integrations-ui-" + Guid.NewGuid().ToString("N"));
        internal string Settings => Path.Combine(_root, "settings.json");
        internal Admin Admin { get; } = new();
        internal Clipboard Clipboard { get; } = new();
        internal Confirmation Confirmation { get; } = new();
        internal IntegrationsViewModel Model { get; }
        internal string Stable => Path.Combine(_root, "stable-hook");
        internal string StableUsage => Path.Combine(_root, "stable-usage");
        internal Fixture()
        {
            // Never the real %LOCALAPPDATA%: the stable folder is also inside the temporary root.
            var build = Path.Combine(_root, "build");
            Directory.CreateDirectory(build);
            foreach (var name in new[] { "PanelOS.ClaudeHook.exe", "PanelOS.ClaudeHook.dll", "PanelOS.ClaudeHook.deps.json", "PanelOS.ClaudeHook.runtimeconfig.json" })
                File.WriteAllText(Path.Combine(build, name), "fake " + name);
            Model = new(Admin, new ClaudeHookInstaller(Settings, Path.Combine(build, "PanelOS.ClaudeHook.exe"), Stable),
                new ClaudeHookInstaller(Settings, Path.Combine(build, "PanelOS.ClaudeHook.exe"), StableUsage, ClaudeSettingsEntry.UsageStatusLine),
                Clipboard, Confirmation);
        }
        public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }
}

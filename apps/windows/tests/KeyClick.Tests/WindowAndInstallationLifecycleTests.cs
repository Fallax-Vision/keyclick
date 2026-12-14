using KeyClick.App;
using KeyClick.Bootstrap;
using KeyClick.Core;
using KeyClick.Infrastructure.Windows;

namespace KeyClick.Tests;

public sealed class WindowAndInstallationLifecycleTests
{
  [Theory]
  [InlineData(true, false, false, true)]
  [InlineData(false, false, false, false)]
  [InlineData(true, true, false, false)]
  [InlineData(true, false, true, false)]
  public void Window_close_hides_only_when_close_to_tray_is_enabled(
    bool closeToTray, bool allowClose, bool appIsExiting, bool expected)
  {
    Assert.Equal(expected, MainWindow.ShouldHideOnClose(closeToTray, allowClose, appIsExiting));
  }

  [Fact]
  public void Installed_code_and_launcher_use_program_files_while_user_data_stays_local()
  {
    var expectedInstallRoot = Path.GetFullPath(Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "KeyClick"));
    var expectedDataRoot = Path.GetFullPath(Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeyClick"));

    Assert.Equal(expectedInstallRoot, Program.InstalledApplicationRoot(), ignoreCase: true);
    Assert.Equal(expectedDataRoot, Program.InstalledDataRoot(), ignoreCase: true);
    Assert.False(string.Equals(expectedInstallRoot, expectedDataRoot, StringComparison.OrdinalIgnoreCase));

    var paths = new AppPaths();
    Assert.Equal(expectedDataRoot, paths.Root, ignoreCase: true);
    Assert.Equal(Path.Combine(expectedInstallRoot, "KeyClick.exe"), paths.Launcher, ignoreCase: true);
  }

  [Fact]
  public async Task Update_waits_for_a_locked_launcher_then_replaces_it_once()
  {
    using var folder = new TempDirectory();
    var setup = Path.Combine(folder.Path, "Setup.exe");
    var launcher = Path.Combine(folder.Path, "KeyClick.exe");
    File.WriteAllText(setup, "new launcher");
    File.WriteAllText(launcher, "old launcher");

    // Permit reads for comparison but deny replacement until Windows releases the handle.
    using var handle = File.OpenRead(launcher);
    var update = Task.Run(() => Program.InstallStableLauncher(setup, launcher));
    try
    {
      Assert.True(SpinWait.SpinUntil(() => Directory.EnumerateFiles(folder.Path, "*.new").Any(), 5000));
      await Task.Delay(100);
      Assert.False(update.IsCompleted);
      Assert.Equal("old launcher", File.ReadAllText(launcher));
    }
    finally
    {
      handle.Dispose();
      await update;
    }

    Assert.True(await update);
    Assert.Equal("new launcher", File.ReadAllText(launcher));
    Assert.False(Program.InstallStableLauncher(setup, launcher));
    Assert.Empty(Directory.EnumerateFiles(folder.Path, "*.new"));
  }

  [Fact]
  public void Persistent_access_denial_preserves_the_working_launcher_and_cleans_up_staging()
  {
    using var folder = new TempDirectory();
    var setup = Path.Combine(folder.Path, "Setup.exe");
    var launcher = Path.Combine(folder.Path, "KeyClick.exe");
    File.WriteAllText(setup, "new launcher");
    File.WriteAllText(launcher, "old launcher");
    File.SetAttributes(launcher, FileAttributes.ReadOnly);
    try
    {
      var failure = Assert.Throws<IOException>(() => Program.InstallStableLauncher(setup, launcher));
      Assert.Contains("KeyClick.exe", failure.Message);
      Assert.NotNull(failure.InnerException);
      Assert.Equal("old launcher", File.ReadAllText(launcher));
      Assert.Empty(Directory.EnumerateFiles(folder.Path, "*.new"));
    }
    finally
    {
      File.SetAttributes(launcher, FileAttributes.Normal);
    }
  }

  [Fact]
  public void Program_files_migration_removes_only_legacy_code_from_the_data_root()
  {
    using var folder = new TempDirectory();
    var dataRoot = Path.Combine(folder.Path, "LocalAppData", "KeyClick");
    var installRoot = Path.Combine(folder.Path, "ProgramFiles", "KeyClick");
    var legacyPayload = Path.Combine(dataRoot, "app-v1.5.1");
    var data = Path.Combine(dataRoot, "data");
    var media = Path.Combine(dataRoot, "media");
    var updates = Path.Combine(dataRoot, "updates");
    Directory.CreateDirectory(legacyPayload);
    Directory.CreateDirectory(data);
    Directory.CreateDirectory(media);
    Directory.CreateDirectory(updates);
    File.WriteAllText(Path.Combine(legacyPayload, "KeyClick.App.exe"), "legacy");
    File.WriteAllText(Path.Combine(dataRoot, "KeyClick.exe"), "legacy launcher");
    File.WriteAllText(Path.Combine(data, "keyclick.db"), "private aggregate data");
    File.WriteAllText(Path.Combine(media, "custom.wav"), "custom media");
    File.WriteAllText(Path.Combine(updates, "download.exe"), "cached update");

    var paths = new AppPaths(dataRoot, DistributionMode.Installed, Path.Combine(installRoot, "KeyClick.exe"));
    paths.CleanupLegacyApplicationFiles();

    Assert.False(Directory.Exists(legacyPayload));
    Assert.False(File.Exists(Path.Combine(dataRoot, "KeyClick.exe")));
    Assert.True(File.Exists(Path.Combine(data, "keyclick.db")));
    Assert.True(File.Exists(Path.Combine(media, "custom.wav")));
    Assert.True(File.Exists(Path.Combine(updates, "download.exe")));
  }

  [Fact]
  public void Privileged_bootstrap_delegates_user_data_cleanup_and_rejects_privileged_restore()
  {
    var root = FindRepositoryRoot();
    var bootstrap = File.ReadAllText(Path.Combine(root, "apps", "windows", "src", "KeyClick.Bootstrap", "Program.cs"));

    Assert.Contains("restoreRequested && !portable && (externalInstall || IsProcessElevated())", bootstrap);
    Assert.Contains("Backups can be restored only by the installed, unelevated KeyClick launcher", bootstrap);
    Assert.Contains("LaunchUserDataPurge", bootstrap);
    Assert.Contains("User data cleanup must run without administrator privileges", bootstrap);
    Assert.Contains("PruneApplicationPayloads(root, versionDirectory);", bootstrap);
    Assert.Contains("previous = candidates", bootstrap);
  }

  [Fact]
  public void Installed_payload_retention_keeps_current_and_one_rollback_version()
  {
    using var folder = new TempDirectory();
    var installRoot = Path.Combine(folder.Path, "ProgramFiles", "KeyClick");
    var old = Directory.CreateDirectory(Path.Combine(installRoot, "app-v1.6.0"));
    var previous = Directory.CreateDirectory(Path.Combine(installRoot, "app-v1.6.1"));
    var current = Directory.CreateDirectory(Path.Combine(installRoot, "app-v1.6.2"));
    var invalid = Directory.CreateDirectory(Path.Combine(installRoot, "app-vbroken"));
    Directory.CreateDirectory(Path.Combine(installRoot, "unrelated"));
    foreach (var directory in new[] { old, previous, current })
    {
      File.WriteAllText(Path.Combine(directory.FullName, "KeyClick.App.exe"), "payload");
      File.WriteAllText(Path.Combine(directory.FullName, ".payload-sha256"), new string('a', 64));
    }
    old.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-2);
    previous.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-1);
    current.LastWriteTimeUtc = DateTime.UtcNow;
    invalid.LastWriteTimeUtc = DateTime.UtcNow.AddDays(1);

    Program.PruneApplicationPayloads(installRoot, current.FullName);

    Assert.False(Directory.Exists(old.FullName));
    Assert.True(Directory.Exists(previous.FullName));
    Assert.True(Directory.Exists(current.FullName));
    Assert.False(Directory.Exists(invalid.FullName));
    Assert.True(Directory.Exists(Path.Combine(installRoot, "unrelated")));
  }

  private static string FindRepositoryRoot()
  {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "KeyClick.sln"))) directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
  }

  private sealed class TempDirectory : IDisposable
  {
    public TempDirectory()
    {
      Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"keyclick-install-test-{Guid.NewGuid():N}");
      Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
      if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }
  }
}

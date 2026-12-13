using System.IO.Compression;
using KeyClick.Bootstrap;
using KeyClick.Infrastructure.Windows;

namespace KeyClick.Tests;

public sealed class BackupTests
{
  [Fact]
  public async Task Backup_round_trip_contract_contains_database_and_media()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    paths.EnsureCreated();
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    await store.SaveSettingsAsync(new() { LaunchAtStartup = true });
    await File.WriteAllTextAsync(System.IO.Path.Combine(paths.Sounds, "sample.wav"), "audio");
    var service = new BackupService(paths);

    var archivePath = await service.CreateAsync();
    await service.ValidateAsync(archivePath);

    using var archive = ZipFile.OpenRead(archivePath);
    Assert.Contains(archive.Entries, entry => entry.FullName == "data/keyclick.db");
    Assert.Contains(archive.Entries, entry => entry.FullName == "media/sounds/sample.wav");
    Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith("-wal") || entry.FullName.EndsWith("-shm"));
    Assert.Empty(Directory.GetFiles(paths.Backups, ".snapshot-*"));
    var copy = new AppPaths(Path.Combine(folder.Path, "restored"));
    copy.EnsureCreated();
    archive.GetEntry("data/keyclick.db")!.ExtractToFile(copy.Database);
    await using var restored = new SqliteAppStore(copy);
    await restored.InitializeAsync();
    Assert.True((await restored.LoadSettingsAsync()).LaunchAtStartup);
  }

  [Fact]
  public async Task Failed_snapshot_leaves_no_database_or_archive_staging_files()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    paths.EnsureCreated();
    await File.WriteAllTextAsync(paths.Database, "not a database");
    await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => new BackupService(paths).CreateAsync());
    Assert.Empty(Directory.GetFiles(paths.Backups));
  }

  [Fact]
  public async Task Restore_preview_reports_contents_and_protects_the_chosen_backup_during_rotation()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    paths.EnsureCreated();
    await using (var store = new SqliteAppStore(paths)) await store.InitializeAsync();
    var sound = Path.Combine(paths.Sounds, "sample.wav");
    await File.WriteAllBytesAsync(sound, [1, 2, 3]);
    var service = new BackupService(paths);
    var path = await service.CreateAsync(BackupReason.PreDestructiveAction);
    var databaseBytes = new FileInfo(paths.Database).Length;
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
    string hash;
    using (var preview = await service.PreviewAsync(path))
    {
      Assert.Equal(1, preview.DataFiles);
      Assert.Equal(1, preview.MediaFiles);
      Assert.Equal(databaseBytes + 3, preview.ExpandedBytes);
      Assert.Equal(new FileInfo(path).Length, preview.ArchiveBytes);
      Assert.Single(Directory.GetFiles(paths.Backups));
      hash = preview.Sha256;
      await File.WriteAllBytesAsync(sound, [4]);
      await service.CreateAsync(BackupReason.PreDestructiveAction);
      Assert.True(File.Exists(path));
      Assert.Throws<IOException>(() => File.OpenWrite(path).Dispose());
    }
    Program.ApplyRestore(paths.Root, path, hash);
    Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(sound));
    Assert.Empty(Directory.GetDirectories(paths.Root, ".restore-*"));
  }

  [Fact]
  public async Task Changed_backup_is_rejected_before_replacing_local_files()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    paths.EnsureCreated();
    await using (var store = new SqliteAppStore(paths)) await store.InitializeAsync();
    var service = new BackupService(paths);
    var path = await service.CreateAsync();
    string hash;
    using (var preview = await service.PreviewAsync(path))
    {
      Assert.Equal(0, preview.MediaFiles);
      hash = preview.Sha256;
    }
    await File.AppendAllTextAsync(path, "changed");
    await File.WriteAllTextAsync(paths.Database, "keep me");
    Assert.Throws<InvalidDataException>(() => Program.ApplyRestore(paths.Root, path, hash));
    Assert.Equal("keep me", await File.ReadAllTextAsync(paths.Database));
    Assert.Empty(Directory.GetDirectories(paths.Root, ".restore-*"));
  }

  [Fact]
  public async Task Restore_preview_rejects_a_non_database_before_confirmation()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    var path = Path.Combine(folder.Path, "invalid.zip");
    using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
    using (var stream = archive.CreateEntry("data/keyclick.db").Open())
      stream.Write(new byte[1024]);
    await Assert.ThrowsAsync<InvalidDataException>(() => new BackupService(paths).PreviewAsync(path));
    Assert.False(Directory.Exists(paths.Backups));
  }

  [Fact]
  public async Task Restore_validation_rejects_path_traversal()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(System.IO.Path.Combine(folder.Path, "state"));
    paths.EnsureCreated();
    var archivePath = System.IO.Path.Combine(folder.Path, "malicious.zip");
    using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
    {
      archive.CreateEntry("data/keyclick.db");
      archive.CreateEntry("../outside.txt");
    }

    await Assert.ThrowsAsync<InvalidDataException>(() => new BackupService(paths).ValidateAsync(archivePath));
    await Assert.ThrowsAsync<InvalidDataException>(() => new BackupService(paths).PreviewAsync(archivePath));
    using var unlocked = File.OpenWrite(archivePath);
  }

  [Theory]
  [InlineData("data/pointer-experimental-active")]
  [InlineData("data/pointer-recovery.json")]
  public async Task Restore_validation_rejects_pointer_recovery_state(string entryName)
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(System.IO.Path.Combine(folder.Path, "state"));
    paths.EnsureCreated();
    var archivePath = System.IO.Path.Combine(folder.Path, "unsafe-recovery.zip");
    using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
    {
      archive.CreateEntry("data/keyclick.db");
      archive.CreateEntry(entryName);
    }

    await Assert.ThrowsAsync<InvalidDataException>(() => new BackupService(paths).ValidateAsync(archivePath));
  }

  private sealed class TemporaryFolder : IDisposable
  {
    public TemporaryFolder()
    {
      Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"KeyClick.BackupTests.{Guid.NewGuid():N}");
      Directory.CreateDirectory(Path);
    }
    public string Path { get; }
    public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
  }
}

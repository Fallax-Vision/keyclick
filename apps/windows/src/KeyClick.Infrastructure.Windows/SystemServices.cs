using System.IO.Compression;
using System.Security.Cryptography;
using KeyClick.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace KeyClick.Infrastructure.Windows;

public sealed class StartupService(AppPaths paths)
{
  private readonly string _runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

  internal StartupService(AppPaths paths, string runKey) : this(paths) => _runKey = runKey;

  public bool CanManageStartup => paths.Mode == DistributionMode.Installed;
  private string Command => $"\"{paths.Launcher}\" --startup";

  private bool OwnsEntry(string? command) =>
    string.Equals(command, Command, StringComparison.OrdinalIgnoreCase) ||
    string.Equals(command, $"\"{Path.Combine(paths.Root, "KeyClick.exe")}\" --startup", StringComparison.OrdinalIgnoreCase);

  public bool IsEnabled()
  {
    if (!CanManageStartup) return false;
    using var key = Registry.CurrentUser.OpenSubKey(_runKey, false);
    return OwnsEntry(key?.GetValue("KeyClick") as string);
  }

  public void SetEnabled(bool enabled)
  {
    if (!CanManageStartup) return;
    using var key = Registry.CurrentUser.CreateSubKey(_runKey, true);
    var current = key.GetValue("KeyClick") as string;
    if (enabled)
    {
      if (!string.Equals(current, Command, StringComparison.OrdinalIgnoreCase)) key.SetValue("KeyClick", Command);
    }
    else if (OwnsEntry(current)) key.DeleteValue("KeyClick", false);
  }
}

public sealed class BackupPreview : IDisposable
{
  private readonly FileStream _file;
  public int DataFiles { get; }
  public int MediaFiles { get; }
  public long ExpandedBytes { get; }
  public long ArchiveBytes => _file.Length;
  public DateTime Modified { get; }
  public string Sha256 { get; }

  internal BackupPreview(FileStream file, int dataFiles, int mediaFiles, long expandedBytes, string sha256)
  {
    _file = file;
    DataFiles = dataFiles;
    MediaFiles = mediaFiles;
    ExpandedBytes = expandedBytes;
    Modified = File.GetLastWriteTime(file.Name);
    Sha256 = sha256;
  }

  // Keep the selected backup readable and protected from rotation during safety backup creation.
  public void Dispose() => _file.Dispose();
}

public sealed class BackupService(AppPaths paths)
{
  public const long MaxRestoreBytes = 1024L * 1024 * 1024;
  public const int MaxRestoreEntries = 10_000;
  private readonly StorageRetentionService _retention = new(paths);

  public async Task<string> CreateAsync(BackupReason reason = BackupReason.General, CancellationToken cancellationToken = default)
  {
    paths.EnsureCreated();
    var reasonName = reason switch
    {
      BackupReason.PreUpdate => "pre-update",
      BackupReason.PreDestructiveAction => "pre-destructive",
      _ => "general"
    };
    var output = Path.Combine(paths.Backups, $"KeyClick-{reasonName}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.zip");
    try
    {
      await Task.Run(() =>
      {
        using var archive = ZipFile.Open(output, ZipArchiveMode.Create);
        AddDatabaseSnapshot(archive, cancellationToken);
        AddDirectory(archive, paths.Data, "data");
        AddDirectory(archive, paths.Media, "media");
      }, cancellationToken);
      await ValidateAsync(output, cancellationToken);
      await _retention.PruneBackupsAsync(cancellationToken);
      return output;
    }
    catch
    {
      await Task.Run(() =>
      {
        try { File.Delete(output); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
      }, CancellationToken.None);
      throw;
    }
  }

  public Task ValidateAsync(string archivePath, CancellationToken cancellationToken = default) => Task.Run(() =>
  {
    using var file = File.OpenRead(archivePath);
    Inspect(file, cancellationToken);
  }, cancellationToken);

  public Task<BackupPreview> PreviewAsync(string archivePath, CancellationToken cancellationToken = default) => Task.Run(async () =>
  {
    var file = File.OpenRead(archivePath);
    try
    {
      var (data, media, expanded) = Inspect(file, cancellationToken);
      file.Position = 0;
      var hash = await SHA256.HashDataAsync(file, cancellationToken);
      return new BackupPreview(file, data, media, expanded, Convert.ToHexString(hash));
    }
    catch
    {
      file.Dispose();
      throw;
    }
  }, cancellationToken);

  private static (int Data, int Media, long Expanded) Inspect(FileStream file, CancellationToken cancellationToken)
  {
    if (file.Length > 500L * 1024 * 1024) throw new InvalidDataException("Backup archives must be 500 MB or smaller.");
    using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
    if (archive.Entries.Count is 0 or > MaxRestoreEntries) throw new InvalidDataException("The backup contains an invalid number of entries.");
    long expanded = 0;
    int data = 0, media = 0;
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in archive.Entries)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var normalized = entry.FullName.Replace('\\', '/');
      if (normalized.StartsWith('/') || normalized.Contains("../", StringComparison.Ordinal) ||
          !(normalized.StartsWith("data/", StringComparison.Ordinal) || normalized.StartsWith("media/", StringComparison.Ordinal)) ||
          !names.Add(normalized) || IsUnsafeRecoveryEntry(normalized))
        throw new InvalidDataException("The archive is not a valid KeyClick backup.");
      if (entry.Length > MaxRestoreBytes - expanded) throw new InvalidDataException("The expanded backup is unexpectedly large.");
      expanded += entry.Length;
      if (normalized.EndsWith('/')) continue;
      if (normalized.StartsWith("data/", StringComparison.Ordinal)) data++;
      else media++;
    }
    var database = archive.Entries.SingleOrDefault(entry => entry.FullName.Replace('\\', '/').Equals("data/keyclick.db", StringComparison.OrdinalIgnoreCase))
      ?? throw new InvalidDataException("The backup does not contain a KeyClick database.");
    // Inspect only the signature. Never extract or execute queries against the selected database.
    using var stream = database.Open();
    Span<byte> header = stackalloc byte[16];
    if (database.Length < 512 || stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
        !header.SequenceEqual("SQLite format 3\0"u8))
      throw new InvalidDataException("The backup does not contain a KeyClick database.");
    return (data, media, expanded);
  }

  private void AddDatabaseSnapshot(ZipArchive archive, CancellationToken cancellationToken)
  {
    // SQLite includes committed WAL pages and keeps the snapshot consistent while capture continues.
    var snapshot = Path.Combine(paths.Backups, $".snapshot-{Guid.NewGuid():N}.tmp");
    try
    {
      using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = paths.Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
      using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = snapshot, Pooling = false }.ToString()))
      {
        source.Open();
        source.BackupDatabase(destination);
      }
      cancellationToken.ThrowIfCancellationRequested();
      archive.CreateEntryFromFile(snapshot, "data/keyclick.db", CompressionLevel.Optimal);
    }
    finally { File.Delete(snapshot); }
  }

  private static void AddDirectory(ZipArchive archive, string directory, string root)
  {
    if (!Directory.Exists(directory)) return;
    foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
    {
      if (file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)) continue;
      var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
      if (root == "data" && relative.Equals("keyclick.db", StringComparison.OrdinalIgnoreCase)) continue;
      if (IsUnsafeRecoveryEntry($"{root}/{relative}")) continue;
      archive.CreateEntryFromFile(file, $"{root}/{relative}", CompressionLevel.Optimal);
    }
  }

  private static bool IsUnsafeRecoveryEntry(string name) =>
    name.Equals("data/pointer-experimental-active", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("data/pointer-recovery.json", StringComparison.OrdinalIgnoreCase);
}

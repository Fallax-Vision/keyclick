using KeyClick.Core;
using KeyClick.Infrastructure.Windows;
using KeyClick.Updater;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace KeyClick.Tests;

public sealed class StatisticsPrivacyAndProfileTests
{
  [Fact]
  public void New_install_defaults_are_cream_keys_key_down_and_independent_statistics()
  {
    var settings = new AppSettings();
    Assert.Equal(BuiltInCatalog.DefaultPackId, settings.ActivePackId);
    Assert.Equal(0.30f, settings.MasterVolume);
    Assert.Equal(KeyboardSoundTiming.KeyDown, settings.KeyboardSoundTiming);
    Assert.Equal(SoundPackViewMode.Grid, settings.SoundPackViewMode);
    Assert.True(settings.KeyboardStatisticsEnabled);
    Assert.True(settings.PointerStatisticsEnabled);
    Assert.True(settings.ScrollingStatisticsEnabled);
    Assert.True(settings.SoundsEnabled);
    Assert.False(settings.WellnessEnabled);
    Assert.False(settings.PackRotation.Enabled);
  }

  [Fact]
  public async Task Existing_settings_without_timing_migrate_to_key_up()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    await using (var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False"))
    {
      await connection.OpenAsync();
      var command = connection.CreateCommand();
      command.CommandText = "INSERT OR REPLACE INTO settings(key,value_json,updated_utc) VALUES('app',$json,$now);";
      command.Parameters.AddWithValue("$json", "{\"activePackId\":\"clicky-switch\",\"soundsEnabled\":true}");
      command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
      await command.ExecuteNonQueryAsync();
    }
    var loaded = await store.LoadSettingsAsync();
    Assert.Equal(KeyboardSoundTiming.KeyUp, loaded.KeyboardSoundTiming);
    Assert.Equal("clicky-switch", loaded.ActivePackId);
  }

  [Fact]
  public async Task Earlier_privacy_confirmation_requires_the_application_statistics_disclosure()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    await using var service = new StatisticsService(store, new AppSettings
    {
      StatisticsDisclosureConfirmed = true,
      StatisticsDisclosureVersion = AppSettings.CurrentStatisticsDisclosureVersion - 1
    });
    Assert.False(service.TryRecord(new(
      new(InputKind.KeyboardKey, 0x1E, DeviceFamily: DeviceFamily.Keyboard),
      0x41, KeyVariant.Base, InputGroup.Letters, InputPhase.Down, Stopwatch.GetTimestamp(), @"C:\Private\Writer.exe")));
  }

  [Fact]
  public async Task Filename_only_statistics_exclusion_matches_a_resolved_full_path()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    await using var service = new StatisticsService(store, new AppSettings
    {
      StatisticsDisclosureConfirmed = true,
      StatisticsDisclosureVersion = AppSettings.CurrentStatisticsDisclosureVersion,
      StatisticsExcludedExecutables = ["PrivateWriter.exe"]
    });

    Assert.False(service.TryRecord(new(
      new(InputKind.KeyboardKey, 0x1E, DeviceFamily: DeviceFamily.Keyboard),
      0x41, KeyVariant.Base, InputGroup.Letters, InputPhase.Down, Stopwatch.GetTimestamp(), @"C:\Private\PrivateWriter.exe")));
  }

  [Fact]
  public async Task Hourly_statistics_query_breakdown_delete_and_idempotent_transfer_work()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    var bucket = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
    await store.MergeStatisticsAsync([
      new(new(bucket, InputKind.KeyboardKey, DeviceFamily.Keyboard, 0x1E, false, InputGroup.Letters), 10, 900, 900, 0, 10, 0, 1),
      new(new(bucket, InputKind.PointerButton, DeviceFamily.ExternalMouse, 1, false, InputGroup.PointerPrimary), 4, 400, 0, 400, 0, 4, 1),
      new(new(bucket, InputKind.Wheel, DeviceFamily.Trackpad, 6, false, InputGroup.Wheel), 3, 100, 0, 100, 0, 0, 1),
      new(new(bucket.AddDays(1), InputKind.PointerButton, DeviceFamily.Trackpad, 1, false, InputGroup.PointerPrimary), 7, 700, 0, 700, 0, 5, 1)
    ]);
    var query = new StatisticsQuery(bucket, bucket.AddHours(1));
    var snapshot = await store.QueryStatisticsAsync(query);
    Assert.Equal(10, snapshot.KeyboardPresses);
    Assert.Equal(4, snapshot.PointerClicks);
    Assert.Equal(3, snapshot.VerticalScroll);
    Assert.Contains(snapshot.Breakdown, item => item.PhysicalCode == 0x1E && item.Count == 10);

    var transfer = await store.ExportStatisticsAsync(false);
    await store.ImportStatisticsAsync(transfer, false);
    Assert.Equal(10, (await store.QueryStatisticsAsync(query)).KeyboardPresses);

    await store.DeleteStatisticsAsync(new(bucket, bucket.AddHours(1), new HashSet<StatisticsCategory> { StatisticsCategory.Pointer }, false));
    var afterPointerDelete = await store.QueryStatisticsAsync(query);
    Assert.Equal(10, afterPointerDelete.KeyboardPresses);
    Assert.Equal(0, afterPointerDelete.PointerClicks);
    Assert.Equal(7, (await store.QueryStatisticsAsync(new(bucket.AddDays(1), bucket.AddDays(1).AddHours(1)))).PointerClicks);

    await store.DeleteStatisticsAsync(new(bucket, bucket.AddHours(1), new HashSet<StatisticsCategory> { StatisticsCategory.Keyboard }, false));
    var afterDelete = await store.QueryStatisticsAsync(query);
    Assert.Equal(0, afterDelete.KeyboardPresses);
    Assert.Equal(0, afterDelete.PointerClicks);
  }

  [Fact]
  public async Task Wellness_only_profiles_exclude_activity_even_when_importing_legacy_files()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    var bucket = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
    await store.MergeStatisticsAsync([
      new(new(bucket, InputKind.KeyboardKey, DeviceFamily.Keyboard, 30, false, InputGroup.Letters), 10, 900, 900, 0, 10, 0, 1)
    ]);
    await store.SaveWellnessAchievementAsync(new("goal", "keyboard", new(2026, 8, 12), 10, 10, bucket));
    var transfer = new ProfileTransferService(paths, store, store);
    var file = Path.Combine(folder.Path, "wellness.keyclickprofile");
    var wellness = await transfer.PrepareExportAsync(new(SettingsAndMappings: false, WellnessAchievements: true));
    Assert.Null(wellness.Summary.StatisticsBuckets);
    Assert.Null(wellness.Summary.Overrides);
    Assert.Equal(1, wellness.Summary.WellnessAchievements);
    await wellness.SaveAsync(file);
    var bytes = await File.ReadAllBytesAsync(file);
    using (var archive = new ZipArchive(new MemoryStream(bytes[9..])))
    using (var data = await JsonDocument.ParseAsync(archive.GetEntry("statistics.json")!.Open()))
    {
      foreach (var name in new[] { "sourceIds", "inputs", "summaries" })
        Assert.Equal(0, data.RootElement.GetProperty(name).GetArrayLength());
      Assert.Equal(1, data.RootElement.GetProperty("achievements").GetArrayLength());
    }

    // Older wellness-only files contained a full statistics payload despite the manifest.
    await transfer.ExportAsync(file, new(SettingsAndMappings: false, Statistics: true, WellnessAchievements: true));
    bytes = await File.ReadAllBytesAsync(file);
    using var payload = new MemoryStream();
    payload.Write(bytes.AsSpan(9));
    payload.Position = 0;
    using (var archive = new ZipArchive(payload, ZipArchiveMode.Update, leaveOpen: true))
    {
      using var manifest = archive.GetEntry("manifest.json")!.Open();
      var json = System.Text.Json.Nodes.JsonNode.Parse(manifest)!;
      json["sections"] = new System.Text.Json.Nodes.JsonArray("wellness-achievements");
      manifest.SetLength(0);
      JsonSerializer.Serialize(manifest, json);
    }
    await File.WriteAllBytesAsync(file, [.. bytes[..9], .. payload.ToArray()]);
    var target = new AppPaths(Path.Combine(folder.Path, "import"));
    await using var destination = new SqliteAppStore(target);
    await destination.InitializeAsync();
    await new ProfileTransferService(target, destination, destination).ImportAsync(file, null, false);
    var imported = await destination.ExportStatisticsAsync(true);
    Assert.Empty(imported.Inputs);
    Assert.Empty(imported.Summaries);
    Assert.Equal("goal", Assert.Single(imported.Achievements).Id);
  }

  [Theory]
  [InlineData("statistics_input_hourly")]
  [InlineData("statistics_application_hourly")]
  public async Task Delete_waits_for_successful_writes_and_retries_only_unsaved_counts(string table)
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    await using var service = new StatisticsService(store, new AppSettings
    {
      StatisticsDisclosureConfirmed = true,
      StatisticsDisclosureVersion = AppSettings.CurrentStatisticsDisclosureVersion
    });
    await using var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False");
    await connection.OpenAsync();
    using var command = connection.CreateCommand();
    var states = new List<StatisticsSaveState>();
    service.SaveStateChanged += () => states.Add(service.SaveState);
    Assert.Equal(StatisticsSaveState.Ready, service.SaveState);
    await service.FlushAsync();
    Assert.Empty(states);
    command.CommandText = $"CREATE TRIGGER fail_write BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT, 'test'); END;";
    await command.ExecuteNonQueryAsync();
    var query = new StatisticsQuery(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
    var request = new StatisticsDeleteRequest(null, null, new HashSet<StatisticsCategory> { StatisticsCategory.Keyboard }, false);
    Assert.True(service.TryRecord(new(
      new(InputKind.KeyboardKey, 30, DeviceFamily: DeviceFamily.Keyboard),
      65, KeyVariant.Base, InputGroup.Letters, InputPhase.Down, Stopwatch.GetTimestamp(), "Writer.exe")));
    await Assert.ThrowsAsync<SqliteException>(() => service.DeleteAsync(request));
    Assert.Equal(StatisticsSaveState.Failed, service.SaveState);
    command.CommandText = "DROP TRIGGER fail_write;";
    await command.ExecuteNonQueryAsync();
    Assert.Equal(1, (await service.QueryAsync(query)).KeyboardPresses);
    Assert.Equal(1, Assert.Single(await service.QueryApplicationAsync(query)).KeyboardPresses);
    await service.FlushAsync();
    Assert.Equal(new[] { StatisticsSaveState.Pending, StatisticsSaveState.Saving, StatisticsSaveState.Failed,
      StatisticsSaveState.Saving, StatisticsSaveState.Saved }, states);
    Assert.Equal(1, (await store.QueryStatisticsAsync(query)).KeyboardPresses);
    Assert.Equal(1, Assert.Single(await store.QueryApplicationStatisticsAsync(query)).KeyboardPresses);
    await service.DeleteAsync(request);
    Assert.Equal(0, (await service.QueryAsync(query)).KeyboardPresses);
    Assert.Empty(await service.QueryApplicationAsync(query));
    Assert.True(service.TryRecord(new(
      new(InputKind.KeyboardKey, 30, DeviceFamily: DeviceFamily.Keyboard),
      65, KeyVariant.Base, InputGroup.Letters, InputPhase.Down, Stopwatch.GetTimestamp())));
    Assert.Equal(1, (await service.QueryAsync(query)).PeakTypingKeysPerMinute);
  }

  [Fact]
  public async Task Preview_matches_the_frozen_profile_and_cancel_keeps_the_previous_file()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    var bucket = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
    await store.MergeStatisticsAsync([
      new(new(bucket, InputKind.KeyboardKey, DeviceFamily.Keyboard, 30, false, InputGroup.Letters), 10, 900, 900, 0, 10, 0, 1)
    ]);
    var media = Path.Combine(paths.Sounds, "sample.wav");
    await File.WriteAllBytesAsync(media, [1, 2, 3]);
    await File.WriteAllTextAsync(Path.Combine(paths.Sounds, "ignored.txt"), "excluded");
    var profiles = new ProfileTransferService(paths, store, store);
    var prepared = await profiles.PrepareExportAsync(new(Statistics: true, CustomPacksAndAudio: true));
    Assert.False(prepared.Summary.Encrypted);
    Assert.NotNull(prepared.Summary.Overrides);
    Assert.Equal(1, prepared.Summary.StatisticsBuckets);
    Assert.Equal(1, prepared.Summary.InputRows);
    Assert.Null(prepared.Summary.WellnessAchievements);
    Assert.Null(prepared.Summary.SavedPrompts);
    Assert.Equal(1, prepared.Summary.Sounds);
    Assert.Equal(0, prepared.Summary.Packs);
    var file = Path.Combine(folder.Path, "selected.keyclickprofile");
    Assert.False(File.Exists(file));
    await File.WriteAllTextAsync(file, "previous");
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepared.SaveAsync(file, new CancellationToken(true)));
    Assert.Equal("previous", await File.ReadAllTextAsync(file));
    Assert.Empty(Directory.GetFiles(folder.Path, "*.tmp"));
    File.Delete(media);
    await store.MergeStatisticsAsync([
      new(new(bucket.AddHours(1), InputKind.KeyboardKey, DeviceFamily.Keyboard, 30, false, InputGroup.Letters), 2, 900, 900, 0, 2, 0, 2)
    ]);
    await prepared.SaveAsync(file);
    Assert.Equal(prepared.Length, new FileInfo(file).Length);
    var preview = await profiles.PreviewAsync(file, null);
    Assert.Equal(1, preview.MediaFileCount);
    Assert.Equal(1, preview.StatisticsBucketCount);
  }

  [Fact]
  public async Task Statistics_shutdown_flushes_pending_aggregate_events()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    var settings = new AppSettings
    {
      StatisticsDisclosureConfirmed = true,
      StatisticsDisclosureVersion = AppSettings.CurrentStatisticsDisclosureVersion
    };
    var service = new StatisticsService(store, settings);
    Assert.True(service.TryRecord(new(
      new(InputKind.KeyboardKey, 0x1E, DeviceFamily: DeviceFamily.Keyboard),
      0x41, KeyVariant.Base, InputGroup.Letters, InputPhase.Down, Stopwatch.GetTimestamp())));
    await service.DisposeAsync();

    var snapshot = await store.QueryStatisticsAsync(new(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1)));
    Assert.Equal(1, snapshot.KeyboardPresses);
  }

  [Fact]
  public async Task Application_statistics_are_salted_live_local_totals_and_never_enter_profiles()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    var service = new StatisticsService(store, new AppSettings
    {
      StatisticsDisclosureConfirmed = true,
      StatisticsDisclosureVersion = AppSettings.CurrentStatisticsDisclosureVersion
    });
    var applicationPath = @"C:\Private\PrivateWriter.exe";
    var timestamp = Stopwatch.GetTimestamp();
    Assert.True(service.TryRecord(new(
      new(InputKind.KeyboardKey, 0x1E, DeviceFamily: DeviceFamily.Keyboard),
      0x41, KeyVariant.Base, InputGroup.Letters, InputPhase.Down, timestamp, applicationPath)));
    Assert.True(service.TryRecord(new(
      new(InputKind.PointerButton, 1, DeviceFamily: DeviceFamily.ExternalMouse),
      0, KeyVariant.Base, InputGroup.PointerPrimary, InputPhase.Up, timestamp + 1, applicationPath)));
    Assert.True(service.TryRecord(new(
      new(InputKind.Wheel, 6, DeviceFamily: DeviceFamily.ExternalMouse),
      0, KeyVariant.Base, InputGroup.Wheel, InputPhase.WheelDetent, timestamp + 2, applicationPath)));

    var query = new StatisticsQuery(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
    var live = Assert.Single(await service.QueryApplicationAsync(query));
    Assert.Equal("PrivateWriter", live.DisplayName);
    Assert.Equal(1, live.KeyboardPresses);
    Assert.Equal(1, live.PointerClicks);
    Assert.Equal(1, live.Scrolling);
    Assert.Equal(64, live.ApplicationId.Length);
    Assert.DoesNotContain("PrivateWriter", live.ApplicationId, StringComparison.OrdinalIgnoreCase);
    Assert.Empty(await store.QueryApplicationStatisticsAsync(query));
    Assert.Equal(1, (await service.QueryAsync(query)).KeyboardPresses);

    await service.DisposeAsync();
    var stored = Assert.Single(await store.QueryApplicationStatisticsAsync(query));
    Assert.Equal("PrivateWriter", stored.DisplayName);
    await using (var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=False"))
    {
      await connection.OpenAsync();
      var command = connection.CreateCommand();
      command.CommandText = "SELECT COUNT(*) FROM statistics_application_hourly WHERE application_id LIKE '%PrivateWriter%' OR display_name LIKE '%C:%';";
      Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    var profile = Path.Combine(folder.Path, "statistics.keyclickprofile");
    await new ProfileTransferService(paths, store, store).ExportAsync(profile, new(Statistics: true));
    using var targetFolder = new TemporaryFolder();
    var targetPaths = new AppPaths(targetFolder.Path);
    await using var targetStore = new SqliteAppStore(targetPaths);
    await targetStore.InitializeAsync();
    await new ProfileTransferService(targetPaths, targetStore, targetStore).ImportAsync(profile, null, false);
    Assert.Empty(await targetStore.QueryApplicationStatisticsAsync(query));
    Assert.Equal(1, (await targetStore.QueryStatisticsAsync(query)).KeyboardPresses);

    await store.DeleteStatisticsAsync(new(query.StartUtc, query.EndUtc, new HashSet<StatisticsCategory>
    {
      StatisticsCategory.Keyboard,
      StatisticsCategory.Pointer,
      StatisticsCategory.Scrolling
    }, false));
    Assert.Empty(await store.QueryApplicationStatisticsAsync(query));
  }

  [Fact]
  public async Task Password_protected_profile_round_trips_without_machine_paths()
  {
    using var folder = new TemporaryFolder();
    var paths = new AppPaths(folder.Path);
    await using var store = new SqliteAppStore(paths);
    await store.InitializeAsync();
    await store.SaveSettingsAsync(new AppSettings
    {
      DisplayName = "Portable profile",
      LaunchAtStartup = true,
      OutputDeviceId = "machine-device",
      ExcludedExecutables = [@"C:\private\app.exe"],
      StatisticsExcludedExecutables = [@"C:\private\stats.exe"],
      AllowedIntegrationClients = [@"C:\private\client.exe"],
      FunStatsEnabled = false,
      MetricCardFunFactsEnabled = false,
      FunStatsPreferencesVersion = AppSettings.CurrentFunStatsPreferencesVersion,
      FunFactRotation = FunFactRotation.Daily,
      FunStatsCopyMode = FunStatsCopyMode.ImageAndCaption,
      ScrollCentimetersPerDetent = 2.54,
      HomeFunStatsPeriod = StatisticsPeriod.ThirtyDays,
      SelectedFunStatIds = ["scroll-moon", "custom-personal"],
      DisabledFunFactIds = ["keyboard-planets"],
      CustomFunStats = [new() { Id = "custom-personal", Label = "My clicks", Metric = FunStatMetric.PointerClicks, Target = 500 }],
      StatisticsChartMetricFamily = StatisticsChartMetricFamily.Rates,
      StatisticsChartViewType = StatisticsChartViewType.Bar,
      StatisticsTrendGranularity = StatisticsTrendGranularity.Weekly,
      EnabledStatisticsChartSeries = ["average-wpm", "peak-wpm"],
      PackRotation = new() { Enabled = true, NextDueUtc = DateTimeOffset.UtcNow.AddHours(1), LastWindowsBootTicks = 12345 }
    });
    var service = new ProfileTransferService(paths, store, store);
    var profile = Path.Combine(folder.Path, "test.keyclickprofile");
    await service.ExportAsync(profile, new(Password: "correct horse battery staple"));
    Assert.True(await service.RequiresPasswordAsync(profile));
    await Assert.ThrowsAsync<InvalidDataException>(() => service.PreviewAsync(profile, "wrong password"));
    var preview = await service.PreviewAsync(profile, "correct horse battery staple");
    Assert.Contains("settings-mappings", preview.Sections);
    using var targetFolder = new TemporaryFolder();
    var targetPaths = new AppPaths(targetFolder.Path);
    await using var targetStore = new SqliteAppStore(targetPaths);
    await targetStore.InitializeAsync();
    var imported = await new ProfileTransferService(targetPaths, targetStore, targetStore).ImportAsync(profile, "correct horse battery staple", false);
    Assert.Equal("Portable profile", imported.DisplayName);
    Assert.False(imported.LaunchAtStartup);
    Assert.Equal("default", imported.OutputDeviceId);
    Assert.Empty(imported.ExcludedExecutables);
    Assert.Empty(imported.StatisticsExcludedExecutables);
    Assert.Empty(imported.AllowedIntegrationClients);
    Assert.False(imported.FunStatsEnabled);
    Assert.False(imported.MetricCardFunFactsEnabled);
    Assert.Equal(FunFactRotation.Daily, imported.FunFactRotation);
    Assert.Equal(FunStatsCopyMode.ImageAndCaption, imported.FunStatsCopyMode);
    Assert.Equal(2.54, imported.ScrollCentimetersPerDetent, 2);
    Assert.Equal(StatisticsPeriod.ThirtyDays, imported.HomeFunStatsPeriod);
    Assert.Equal(new[] { "scroll-moon", "custom-personal" }, imported.SelectedFunStatIds);
    Assert.Equal(new[] { "keyboard-planets" }, imported.DisabledFunFactIds);
    var custom = Assert.Single(imported.CustomFunStats);
    Assert.Equal("My clicks", custom.Label);
    Assert.Equal(StatisticsChartMetricFamily.Rates, imported.StatisticsChartMetricFamily);
    Assert.Equal(StatisticsChartViewType.Bar, imported.StatisticsChartViewType);
    Assert.Equal(StatisticsTrendGranularity.Weekly, imported.StatisticsTrendGranularity);
    Assert.Equal(new[] { "average-wpm", "peak-wpm" }, imported.EnabledStatisticsChartSeries);
    Assert.True(imported.PackRotation.Enabled);
    Assert.Null(imported.PackRotation.NextDueUtc);
    Assert.Null(imported.PackRotation.LastWindowsBootTicks);
  }

  [Fact]
  public void Updater_assembly_has_no_reference_to_input_or_statistics_assembly()
  {
    var references = typeof(UpdateService).Assembly.GetReferencedAssemblies().Select(item => item.Name).ToArray();
    Assert.DoesNotContain("KeyClick.Core", references);
    Assert.DoesNotContain("KeyClick.Infrastructure.Windows", references);
    Assert.Empty(typeof(UpdateService).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));
  }

  private sealed class TemporaryFolder : IDisposable
  {
    public TemporaryFolder()
    {
      Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"KeyClick.Tests.{Guid.NewGuid():N}");
      Directory.CreateDirectory(Path);
    }
    public string Path { get; }
    public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
  }
}

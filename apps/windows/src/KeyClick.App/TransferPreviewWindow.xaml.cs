using System.IO;
using System.Windows;
using KeyClick.Core;
using KeyClick.Infrastructure.Windows;
using MessageBox = System.Windows.MessageBox;

namespace KeyClick.App;

public partial class TransferPreviewWindow : Window, IDisposable
{
  private static LocalizationService L => LocalizationService.Current;
  private readonly CancellationTokenSource _loading = new();
  private readonly Func<CancellationToken, Task> _prepare;
  public PreparedProfileExport? Profile { get; private set; }
  public BackupPreview? Backup { get; private set; }

  private void InitializePreview(Window owner, string title, string action)
  {
    InitializeComponent();
    Owner = owner;
    MaxHeight = Math.Min(660, SystemParameters.WorkArea.Height - 40);
    Title = L.Get(title);
    Confirm.Content = L.Get(action);
  }

  public TransferPreviewWindow(Window owner, MainViewModel model, ProfileExportOptions options)
  {
    InitializePreview(owner, "PreviewExport", "ChooseDestination");
    CancelButton.Content = L.Get("EditSelection");
    _prepare = async token =>
    {
      Profile = await model.PrepareProfileExportAsync(options, token);
      token.ThrowIfCancellationRequested();
      Summary.Text = string.Join(Environment.NewLine + Environment.NewLine, Describe(Profile.Summary));
      Notice.Text = L.Get(Profile.Summary.Encrypted ? "ProfileEncrypted" : "ProfileUnencrypted");
      Details.Text = L.Format("ProfileSizeFormat", Profile.Length) + Environment.NewLine + L.Get("ProfileExcludedData");
    };
  }

  public TransferPreviewWindow(Window owner, MainViewModel model, string archivePath)
  {
    InitializePreview(owner, "PreviewRestore", "RestoreAndRestart");
    Confirm.Style = (Style)FindResource("DialogDangerButton");
    _prepare = async token =>
    {
      var preview = await model.PreviewRestoreAsync(archivePath, token);
      if (token.IsCancellationRequested) { preview.Dispose(); return; }
      Backup = preview;
      Summary.Text = Path.GetFileName(archivePath) + Environment.NewLine +
        L.Format("BackupInventoryFormat", preview.Modified, preview.DataFiles, preview.MediaFiles, preview.ArchiveBytes, preview.ExpandedBytes);
      Notice.Text = preview.MediaFiles == 0 ? L.Get("RestoreEmptyMedia") : L.Get("RestoreBackupTitle");
      Details.Text = L.Get("RestoreImpact");
    };
  }

  private static IEnumerable<string> Describe(ProfileExportSummary summary)
  {
    if (summary.Overrides is int inputs) yield return L.Format("ProfileSettingsCount", inputs, summary.Groups, summary.Shortcuts);
    if (summary.Packs is int packs) yield return L.Format("ProfileMediaCount", packs, summary.Sounds);
    if (summary.StatisticsBuckets is int buckets) yield return L.Format("ProfileStatisticsCount", buckets, summary.InputRows);
    if (summary.WellnessAchievements is int wellness) yield return L.Format("ProfileWellnessCount", wellness);
    if (summary.ChallengeResults is int results) yield return L.Format("ProfileHistoryCount", results, summary.ChallengeAchievements);
    if (summary.SavedPrompts is int prompts) yield return L.Format("ProfilePromptCount", prompts);
  }

  private async void Preview_Loaded(object sender, RoutedEventArgs e)
  {
    Loaded -= Preview_Loaded;
    CancelButton.Focus();
    var token = _loading.Token;
    try
    {
      await _prepare(token);
      if (!token.IsCancellationRequested) Confirm.IsEnabled = true;
    }
    catch (Exception exception)
    {
      if (token.IsCancellationRequested) return;
      MessageBox.Show(this, L.Format("ActionFailedFormat", exception.Message), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
      DialogResult = false;
    }
  }

  private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;

  public void Dispose()
  {
    _loading.Cancel();
    _loading.Dispose();
    Backup?.Dispose();
  }
}

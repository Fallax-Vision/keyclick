using System.Windows;
using KeyClick.Core;
using KeyClick.Infrastructure.Windows;
using MessageBox = System.Windows.MessageBox;

namespace KeyClick.App;

public partial class ProfileExportWindow : Window
{
  private readonly MainViewModel _model;
  public PreparedProfileExport? Prepared { get; private set; }
  public ProfileExportWindow(MainViewModel model)
  {
    _model = model;
    InitializeComponent();
    MaxHeight = SystemParameters.WorkArea.Height - 40;
  }
  public ProfileExportOptions Options => new(
    SettingsAndMappings: Settings.IsChecked == true,
    CustomPacksAndAudio: Media.IsChecked == true,
    Statistics: Statistics.IsChecked == true,
    WellnessAchievements: Wellness.IsChecked == true,
    ChallengeHistory: ChallengeHistory.IsChecked == true,
    ChallengePrompts: ChallengePrompts.IsChecked == true,
    Password: Protect.IsChecked == true ? Password.Password : null);
  private void Protect_Changed(object sender, RoutedEventArgs e) { if (PasswordFields is not null) PasswordFields.Visibility = Protect.IsChecked == true ? Visibility.Visible : Visibility.Collapsed; }
  private void Continue_Click(object sender, RoutedEventArgs e)
  {
    if (Settings.IsChecked != true && Media.IsChecked != true && Statistics.IsChecked != true && Wellness.IsChecked != true && ChallengeHistory.IsChecked != true && ChallengePrompts.IsChecked != true) { MessageBox.Show(this, LocalizationService.Current.Get("SelectProfileSection")); return; }
    if (ChallengePrompts.IsChecked == true && Protect.IsChecked != true) { MessageBox.Show(this, LocalizationService.Current.Get("ChallengePromptsRequirePassword")); return; }
    if (Protect.IsChecked == true && (Password.Password.Length < 8 || Password.Password != ConfirmPassword.Password)) { MessageBox.Show(this, LocalizationService.Current.Get("ProfilePasswordInvalid")); return; }
    using var preview = new TransferPreviewWindow(this, _model, Options);
    if (preview.ShowDialog() != true) return;
    Prepared = preview.Profile;
    DialogResult = true;
  }
}

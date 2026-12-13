using KeyClick.Core;
using KeyClick.Infrastructure.Windows;
using Microsoft.Win32;

namespace KeyClick.Tests;

public sealed class StartupServiceTests : IDisposable
{
  private readonly string _key = $@"Software\KeyClick.Tests-{Guid.NewGuid():N}";
  private readonly AppPaths _installed = new();

  [Fact]
  public void Portable_startup_and_reset_leave_sign_in_untouched()
  {
    var portable = new StartupService(new AppPaths(@"C:\Portable\KeyClickData", DistributionMode.Portable), _key);
    Assert.False(portable.CanManageStartup);
    portable.SetEnabled(true);
    Assert.Null(Registry.CurrentUser.OpenSubKey(_key));

    using var key = Registry.CurrentUser.CreateSubKey(_key);
    var command = $"\"{_installed.Launcher}\" --startup";
    key.SetValue("KeyClick", command);
    Assert.False(portable.IsEnabled());
    portable.SetEnabled(true);
    Assert.Equal(command, key.GetValue("KeyClick"));
    portable.SetEnabled(false);
    Assert.Equal(command, key.GetValue("KeyClick"));
  }

  [Fact]
  public void Installed_startup_recognizes_only_current_and_legacy_launchers()
  {
    var startup = new StartupService(_installed, _key);
    using var key = Registry.CurrentUser.CreateSubKey(_key);
    const string other = "\"C:\\Other\\KeyClick.exe\" --startup";
    key.SetValue("KeyClick", other);
    Assert.False(startup.IsEnabled());
    startup.SetEnabled(false);
    Assert.Equal(other, key.GetValue("KeyClick"));

    key.SetValue("KeyClick", $"\"{Path.Combine(_installed.Root, "KeyClick.exe")}\" --startup");
    Assert.True(startup.IsEnabled());
    startup.SetEnabled(true);
    Assert.Equal($"\"{_installed.Launcher}\" --startup", key.GetValue("KeyClick"));
    Assert.True(startup.IsEnabled());
    startup.SetEnabled(false);
    Assert.False(startup.IsEnabled());
    Assert.Null(key.GetValue("KeyClick"));
  }

  public void Dispose() => Registry.CurrentUser.DeleteSubKey(_key, false);
}

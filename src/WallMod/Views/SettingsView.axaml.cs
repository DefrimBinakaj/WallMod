using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using WallMod.Helpers;
using WallMod.State;
using WallMod.ViewModels;

namespace WallMod.Views;

public partial class SettingsView : UserControl
{

    private readonly UniversalAppStore uniVM = App.Services!.GetRequiredService<UniversalAppStore>();

    UpdateVersionHelper updateVersionHelper = new();

    public SettingsView()
    {
        InitializeComponent();
        DataContext = App.Services!.GetRequiredService<SettingsViewModel>();

        ExecVersionCheck();
    }

    private async void ExecVersionCheck()
    {
        // offline / github down / etc -> dont show the update badge
        try
        {
            // off the UI thread - the first request's proxy lookup / http setup runs synchronously and blocks startup
            var (fullyUpdated, _, _) = await Task.Run(() => updateVersionHelper.GetGithubVersionAndInstallLink());
            if (fullyUpdated == false)
            {
                uniVM.UpdateAvailableVisible = true;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("version check failed: " + ex.Message);
        }
    }




}
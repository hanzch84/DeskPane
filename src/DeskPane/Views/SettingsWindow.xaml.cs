using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeskPane.Core;
using DeskPane.Services;

namespace DeskPane.Views;

public partial class SettingsWindow : Window
{
    private readonly PaneManager _manager;
    private bool _loading = true;

    internal SettingsWindow(PaneManager manager)
    {
        _manager = manager;
        InitializeComponent();
        LoadValues();
        _loading = false;
    }

    private void LoadValues()
    {
        var s = _manager.Config.Settings;

        // Appearance
        ThemeCombo.SelectedIndex = s.Theme switch
        {
            AppTheme.FrostedGlass => 0,
            AppTheme.DarkGlass => 1,
            AppTheme.LightGlass => 2,
            _ => 3,
        };
        int iconSz = Math.Clamp(s.IconSize, 28, 80);
        IconSizeSlider.Value = iconSz;
        IconSizeValueText.Text = $"{iconSz}px";

        int opPct = Math.Clamp((int)Math.Round(s.BackgroundOpacity * 100), 5, 85);
        OpacitySlider.Value = opPct;
        OpacityValueText.Text = $"{opPct}%";

        int blurR = Math.Clamp(s.BlurRadius, 0, 24);
        BlurRadiusSlider.Value = blurR;
        BlurRadiusValueText.Text = $"{blurR}";

        int refPct = Math.Clamp((int)Math.Round(s.RefractionStrength * 100), 0, 100);
        RefractionSlider.Value = refPct;
        RefractionValueText.Text = $"{refPct}%";

        int rad = Math.Clamp(s.CornerRadius, 6, 28);
        RadiusSlider.Value = rad;
        RadiusValueText.Text = $"{rad}px";
        BlurCheck.IsChecked = s.Blur;

        // Live wallpaper
        LiveModeCombo.SelectedIndex = s.LiveWallpaper switch
        {
            LiveWallpaperMode.AlwaysOn => 1,
            LiveWallpaperMode.Off => 2,
            _ => 0,
        };
        LiveFpsCombo.SelectedIndex = s.LiveWallpaperFps switch
        {
            <= 20 => 0,
            >= 50 => 2,
            _ => 1,
        };
        UpdateLiveStatusLabel();

        // Auto-Sort
        AutoSortEnabledCheck.IsChecked = s.AutoSortEnabled;
        SourceFolderBox.Text = _manager.AutoSort.EffectiveSourceFolder;
        RefreshRulesList();

        // Shortcuts
        QuickHideHotkeyBox.Text = s.QuickHideHotkey;
        PeekHotkeyBox.Text = s.PeekHotkey;

        // General
        if (DeskPane.Interop.ShellRegistration.IsPackagedMsix)
        {
            AutostartCheck.Content = "Windows 시작 앱 설정 열기 (Microsoft Store 버전은 Windows 설정에서 관리)";
            AutostartCheck.IsChecked = false;
            ExplorerMenuCheck.Visibility = Visibility.Collapsed;
        }
        else
        {
            AutostartCheck.IsChecked = Autostart.IsEnabled;
            ExplorerMenuCheck.IsChecked = s.ExplorerContextMenu && DeskPane.Interop.ShellRegistration.IsContextMenuRegistered;
        }
        DoubleClickHideCheck.IsChecked = s.QuickHideOnDesktopDoubleClick;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PanelAppearance == null) return;

        PanelAppearance.Visibility = NavAppearance.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelAutoSort.Visibility = NavAutoSort.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelShortcuts.Visibility = NavShortcuts.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelGeneral.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        SectionTitle.Text = NavAppearance.IsChecked == true ? "스타일"
            : NavAutoSort.IsChecked == true ? "자동 분류 규칙 (Auto-Sort)"
            : NavShortcuts.IsChecked == true ? "단축키 · Peek 오버레이"
            : "일반";
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ---- Appearance --------------------------------------------------

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedItem is not ComboBoxItem item) return;
        _manager.Config.Settings.Theme = item.Tag?.ToString() switch
        {
            "FrostedGlass" => AppTheme.FrostedGlass,
            "LightGlass" => AppTheme.LightGlass,
            "System" => AppTheme.System,
            _ => AppTheme.DarkGlass,
        };
        _manager.ApplyAppearanceAll();
    }

    private void IconSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int px = (int)Math.Round(e.NewValue);
        if (IconSizeValueText != null) IconSizeValueText.Text = $"{px}px";
        if (_loading) return;
        _manager.Config.Settings.IconSize = px;
        _manager.ApplyAppearanceAll();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int pct = (int)Math.Round(e.NewValue);
        if (OpacityValueText != null) OpacityValueText.Text = $"{pct}%";
        if (_loading) return;
        _manager.Config.Settings.BackgroundOpacity = pct / 100.0;
        _manager.ApplyAppearanceAll();
    }

    private void BlurRadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int blurR = (int)Math.Round(e.NewValue);
        if (BlurRadiusValueText != null) BlurRadiusValueText.Text = $"{blurR}";
        if (_loading) return;
        _manager.Config.Settings.BlurRadius = blurR;
        _manager.ApplyAppearanceAll();
    }

    private void RefractionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int pct = (int)Math.Round(e.NewValue);
        if (RefractionValueText != null) RefractionValueText.Text = $"{pct}%";
        if (_loading) return;
        _manager.Config.Settings.RefractionStrength = pct / 100.0;
        _manager.ApplyAppearanceAll();
    }

    private void RadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int px = (int)Math.Round(e.NewValue);
        if (RadiusValueText != null) RadiusValueText.Text = $"{px}px";
        if (_loading) return;
        _manager.Config.Settings.CornerRadius = px;
        _manager.ApplyAppearanceAll();
    }

    private void BlurCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _manager.SetBlur(BlurCheck.IsChecked == true);
    }

    private void UpdateLiveStatusLabel()
    {
        LiquidGlassRenderer.Instance.DetectLiveWallpaper(out var desc);
        if (LiveStatusText != null) LiveStatusText.Text = desc;
    }

    private void LiveModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LiveModeCombo.SelectedItem is not ComboBoxItem item) return;
        _manager.Config.Settings.LiveWallpaper = item.Tag?.ToString() switch
        {
            "AlwaysOn" => LiveWallpaperMode.AlwaysOn,
            "Off" => LiveWallpaperMode.Off,
            _ => LiveWallpaperMode.Auto,
        };
        _manager.SyncLiveWallpaperLoop();
        _manager.RequestSave();
        UpdateLiveStatusLabel();
    }

    private void LiveFpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LiveFpsCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Tag?.ToString(), out int fps))
        {
            _manager.Config.Settings.LiveWallpaperFps = fps;
            _manager.RequestSave();
        }
    }

    private void RefreshWallpaper_Click(object sender, RoutedEventArgs e)
    {
        _manager.RefreshWallpaperNow();
        UpdateLiveStatusLabel();
    }

    // ---- Auto-Sort ---------------------------------------------------

    private void RefreshRulesList()
    {
        RulesList.ItemsSource = null;
        RulesList.ItemsSource = _manager.Config.AutoSortRules;
    }

    private void AutoSortEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _manager.Config.Settings.AutoSortEnabled = AutoSortEnabledCheck.IsChecked == true;
        _manager.ReloadAutoSort();
    }

    private void PickSourceFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PaneManager.PickFolder(_manager.AutoSort.EffectiveSourceFolder);
        if (path == null) return;
        _manager.Config.Settings.AutoSortSourceFolder = path;
        SourceFolderBox.Text = path;
        _manager.ReloadAutoSort();
    }

    private void PickRuleTarget_Click(object sender, RoutedEventArgs e)
    {
        var path = PaneManager.PickFolder(RuleTargetBox.Text);
        if (path != null) RuleTargetBox.Text = path;
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        var name = RuleNameBox.Text.Trim();
        var exts = RuleExtBox.Text.Trim();
        var keyword = RuleKeywordBox.Text.Trim();
        var target = RuleTargetBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(name))
        {
            ShowSortStatus("규칙 이름을 입력하세요.");
            return;
        }
        if (string.IsNullOrWhiteSpace(exts) && string.IsNullOrWhiteSpace(keyword))
        {
            ShowSortStatus("확장자 또는 파일명 키워드 중 하나 이상 입력하세요.");
            return;
        }
        if (string.IsNullOrWhiteSpace(target))
        {
            ShowSortStatus("이동할 대상 폴더를 선택하세요.");
            return;
        }

        _manager.Config.AutoSortRules.Add(new AutoSortRule
        {
            Name = name,
            Extensions = exts,
            NameContains = keyword,
            TargetFolder = target,
        });
        RefreshRulesList();
        _manager.ReloadAutoSort();
        RuleNameBox.Text = string.Empty;
        RuleExtBox.Text = string.Empty;
        RuleKeywordBox.Text = string.Empty;
        ShowSortStatus($"규칙 '{name}'이(가) 추가되었습니다.");
    }

    private void AddPresets_Click(object sender, RoutedEventArgs e)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var presets = new[]
        {
            new AutoSortRule { Name = "이미지", Extensions = ".png, .jpg, .jpeg, .gif, .webp, .svg", TargetFolder = Path.Combine(user, "Pictures") },
            new AutoSortRule { Name = "문서", Extensions = ".pdf, .doc, .docx, .xls, .xlsx, .ppt, .pptx, .hwp, .txt, .md", TargetFolder = Path.Combine(user, "Documents") },
            new AutoSortRule { Name = "압축파일", Extensions = ".zip, .7z, .rar, .tar, .gz", TargetFolder = Path.Combine(KnownFolders.Downloads, "Archives") },
        };

        int added = 0;
        foreach (var p in presets)
        {
            if (!_manager.Config.AutoSortRules.Any(r => string.Equals(r.Name, p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _manager.Config.AutoSortRules.Add(p);
                added++;
            }
        }
        RefreshRulesList();
        _manager.ReloadAutoSort();
        ShowSortStatus(added > 0 ? $"기본 프리셋 {added}개를 추가했습니다." : "기본 프리셋이 이미 등록되어 있습니다.");
    }

    private void RuleToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) _manager.ReloadAutoSort();
    }

    private void DeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is AutoSortRule rule)
        {
            _manager.Config.AutoSortRules.Remove(rule);
            RefreshRulesList();
            _manager.ReloadAutoSort();
        }
    }

    private void RunSortNow_Click(object sender, RoutedEventArgs e)
    {
        int count = _manager.RunAutoSortNow();
        ShowSortStatus(count > 0 ? $"{count}개 파일을 규칙에 따라 정리했습니다." : "정리할 일치 파일이 없습니다.");
    }

    private void ShowSortStatus(string message)
    {
        SortStatusText.Text = message;
        SortStatusText.Visibility = Visibility.Visible;
    }

    // ---- Shortcuts & Peek --------------------------------------------

    private void ApplyHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var qh = QuickHideHotkeyBox.Text.Trim();
        var pk = PeekHotkeyBox.Text.Trim();

        if (!HotkeyParser.TryParse(qh, out _, out _))
        {
            ShowHotkeyStatus("Quick-Hide 단축키 형식이 올바르지 않습니다. (예: Ctrl+Alt+H)");
            return;
        }
        if (!HotkeyParser.TryParse(pk, out _, out _))
        {
            ShowHotkeyStatus("Peek 단축키 형식이 올바르지 않습니다. (예: Alt+Space)");
            return;
        }

        _manager.Config.Settings.QuickHideHotkey = qh;
        _manager.Config.Settings.PeekHotkey = pk;
        var (qhOk, pkOk) = _manager.ReloadHotkeys();

        if (qhOk && pkOk) ShowHotkeyStatus("단축키가 적용되었습니다.");
        else if (!qhOk && !pkOk) ShowHotkeyStatus("두 단축키 모두 다른 앱에서 사용 중입니다. 다른 조합을 입력해 주세요.");
        else if (!qhOk) ShowHotkeyStatus($"Quick-Hide 단축키({qh})가 다른 앱과 충돌합니다.");
        else ShowHotkeyStatus($"Peek 단축키({pk})가 다른 앱과 충돌합니다.");
    }

    private void TestPeek_Click(object sender, RoutedEventArgs e)
    {
        _manager.TogglePeek();
        ShowHotkeyStatus(_manager.IsPeeking ? "Peek 오버레이 켜짐 (Esc 또는 단축키로 복귀)" : "Peek 오버레이 꺼짐");
    }

    private void ShowHotkeyStatus(string message)
    {
        HotkeyStatusText.Text = message;
        HotkeyStatusText.Visibility = Visibility.Visible;
    }

    // ---- General -----------------------------------------------------

    private void AutostartCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (DeskPane.Interop.ShellRegistration.IsPackagedMsix)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:startupapps")
                {
                    UseShellExecute = true,
                });
            }
            catch { }
            _loading = true;
            AutostartCheck.IsChecked = false;
            _loading = false;
            return;
        }
        Autostart.Set(AutostartCheck.IsChecked == true);
    }

    private void ExplorerMenuCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = ExplorerMenuCheck.IsChecked == true;
        _manager.Config.Settings.ExplorerContextMenu = on;
        DeskPane.Interop.ShellRegistration.SetContextMenu(on);
        _manager.RequestSave();
    }

    private void DoubleClickHide_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) _manager.SetQuickHide(DoubleClickHideCheck.IsChecked == true);
    }
}

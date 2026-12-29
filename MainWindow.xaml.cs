using System.Collections.ObjectModel;
using System.Globalization;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DynamicIsland.Models;
using DynamicIsland.Services;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace DynamicIsland;

public partial class MainWindow : Window
{
    private enum IslandState
    {
        Compact,
        VolumeHud,
        PowerHud,
        ReminderHud,
        Expanded
    }

    private readonly SettingsService _settingsService;
    private readonly MediaService _mediaService;
    private readonly SystemStatusService _systemService;
    private readonly TodoService _todoService;
    private readonly GeminiService _geminiService;

    private readonly ObservableCollection<ChatMessage> _chatMessages = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _hoverLeaveTimer;
    private readonly DispatcherTimer _hudAutoHideTimer;
    private readonly CultureInfo _idCulture = new("id-ID");

    private WinForms.NotifyIcon? _trayIcon;
    private Storyboard? _eqStoryboard;
    private IslandState _state = IslandState.Compact;
    private TodoItem? _activeReminder;
    private CancellationTokenSource? _aiCts;

    private bool _isPinned;
    private bool _isDraggingMediaProgress;
    private bool _updatingVolumeSliders;
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();

        _settingsService = new SettingsService();
        _mediaService = new MediaService(Dispatcher);
        _systemService = new SystemStatusService(Dispatcher);
        _todoService = new TodoService(_settingsService.AppDataFolder, Dispatcher);
        _geminiService = new GeminiService();

        PanelMedia.DataContext = _mediaService.CurrentMedia;
        TodoItemsList.ItemsSource = _todoService.Items;
        AiMessagesList.ItemsSource = _chatMessages;

        _mediaService.MediaUpdated += (_, _) => UpdateCompactMediaUI();
        _systemService.StatusUpdated += (_, snapshot) => UpdateSystemUI(snapshot);
        _systemService.VolumeHudRequested += (_, snapshot) => ShowVolumeHud(snapshot);
        _systemService.PowerHudRequested += (_, snapshot) => ShowPowerHud(snapshot);
        _todoService.ReminderDue += (_, item) => ShowReminderHud(item);
        _todoService.ItemsChanged += (_, _) => UpdateTodoBadges();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _hoverLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _hoverLeaveTimer.Tick += (_, _) =>
        {
            _hoverLeaveTimer.Stop();
            if (!_isPinned && !IsKeyboardFocusInsideInput() && !IslandBorder.IsMouseOver && _state == IslandState.Expanded)
            {
                TransitionTo(IslandState.Compact);
            }
        };

        _hudAutoHideTimer = new DispatcherTimer();
        _hudAutoHideTimer.Tick += (_, _) =>
        {
            _hudAutoHideTimer.Stop();
            if (_state is IslandState.VolumeHud or IslandState.PowerHud or IslandState.ReminderHud)
            {
                TransitionTo(IslandBorder.IsMouseOver && _settingsService.Settings.ExpandOnHover
                    ? IslandState.Expanded
                    : IslandState.Compact);
            }
        };

        BuildEqualizerStoryboard();
        BuildTrayIcon();
        LoadSettingsIntoUI();
        UpdateClock();
        UpdateSystemUI(_systemService.Current);
        UpdateTodoBadges();
        UpdateAiKeyUI();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        PositionTopCenter();
        ApplyTopmostSetting();
        _clockTimer.Start();
        await _mediaService.InitializeAsync();
        UpdateCompactMediaUI();
    }

    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        // Hide from Alt+Tab using WS_EX_TOOLWINDOW
        var hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, exStyle | WsExToolWindow);
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _aiCts?.Cancel();
        _clockTimer.Stop();
        _hoverLeaveTimer.Stop();
        _hudAutoHideTimer.Stop();
        _eqStoryboard?.Stop();
        _mediaService.Dispose();
        _systemService.Dispose();
        _todoService.Dispose();
        _geminiService.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _state != IslandState.Compact)
        {
            _isPinned = false;
            UpdatePinVisual();
            TransitionTo(IslandState.Compact);
            e.Handled = true;
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (!_isPinned && _state == IslandState.Expanded && !IslandBorder.IsMouseOver)
        {
            TransitionTo(IslandState.Compact);
        }
    }

    private void PositionTopCenter()
    {
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
        Top = 0;
        var margin = IslandBorder.Margin;
        margin.Top = Math.Clamp(_settingsService.Settings.TopOffset, 0, 80);
        IslandBorder.Margin = margin;
    }

    private void ApplyTopmostSetting()
    {
        Topmost = _settingsService.Settings.AlwaysOnTop;
        CtxTopmostItem.IsChecked = Topmost;
    }

    #region Tray Icon
    private void BuildTrayIcon()
    {
        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "Dynamic Island",
            Icon = CreateTrayIcon(),
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Buka Dynamic Island", null, (_, _) => Dispatcher.Invoke(() =>
        {
            Show();
            PositionTopCenter();
            TransitionTo(IslandState.Expanded);
        }));
        menu.Items.Add("Pengaturan & Gemini API", null, (_, _) => Dispatcher.Invoke(() =>
        {
            Show();
            TabSystem.IsChecked = true;
            TransitionTo(IslandState.Expanded);
        }));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Keluar", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() =>
        {
            Show();
            PositionTopCenter();
            TransitionTo(_state == IslandState.Expanded ? IslandState.Compact : IslandState.Expanded);
        });
    }

    private static Drawing.Icon CreateTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Drawing.Color.Transparent);

        using var pillBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 16, 16, 22));
        using var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(180, 255, 255, 255), 1.5f);
        g.FillEllipse(pillBrush, 2, 8, 12, 16);
        g.FillEllipse(pillBrush, 18, 8, 12, 16);
        g.FillRectangle(pillBrush, 8, 8, 16, 16);

        using var dotBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 52, 211, 153));
        g.FillEllipse(dotBrush, 8, 13, 6, 6);
        using var ringBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 96, 165, 250));
        g.FillEllipse(ringBrush, 18, 13, 6, 6);

        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }
    #endregion

    #region Equalizer Animation
    private void BuildEqualizerStoryboard()
    {
        _eqStoryboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };

        var a1 = new DoubleAnimation(3, 11, TimeSpan.FromMilliseconds(360)) { EasingFunction = new SineEase() };
        Storyboard.SetTarget(a1, EqBar1);
        Storyboard.SetTargetProperty(a1, new PropertyPath(HeightProperty));

        var a2 = new DoubleAnimation(11, 4, TimeSpan.FromMilliseconds(420)) { EasingFunction = new SineEase() };
        Storyboard.SetTarget(a2, EqBar2);
        Storyboard.SetTargetProperty(a2, new PropertyPath(HeightProperty));

        var a3 = new DoubleAnimation(4, 10, TimeSpan.FromMilliseconds(310)) { EasingFunction = new SineEase() };
        Storyboard.SetTarget(a3, EqBar3);
        Storyboard.SetTargetProperty(a3, new PropertyPath(HeightProperty));

        _eqStoryboard.Children.Add(a1);
        _eqStoryboard.Children.Add(a2);
        _eqStoryboard.Children.Add(a3);
    }
    #endregion

    #region State & Smooth Morph Animations
    private double GetCompactWidth()
    {
        double w = 188;
        if (_mediaService.CurrentMedia.HasSession) w += 30;
        if (_todoService.ActiveCount > 0) w += 38;
        if (!_systemService.Current.HasBattery) w -= 52;
        return Math.Max(160, w);
    }

    private double GetExpandedHeight()
    {
        if (TabMedia.IsChecked == true) return 262;
        if (TabTodo.IsChecked == true) return 352;
        if (TabAi.IsChecked == true) return 392;
        if (TabSystem.IsChecked == true) return 388;
        return 262;
    }

    private void TransitionTo(IslandState nextState)
    {
        _state = nextState;

        if (nextState != IslandState.VolumeHud && nextState != IslandState.PowerHud && nextState != IslandState.ReminderHud)
        {
            _hudAutoHideTimer.Stop();
        }

        // Switch visible content layer
        CompactView.Visibility = nextState == IslandState.Compact ? Visibility.Visible : Visibility.Collapsed;
        VolumeHudView.Visibility = nextState == IslandState.VolumeHud ? Visibility.Visible : Visibility.Collapsed;
        PowerHudView.Visibility = nextState == IslandState.PowerHud ? Visibility.Visible : Visibility.Collapsed;
        ReminderHudView.Visibility = nextState == IslandState.ReminderHud ? Visibility.Visible : Visibility.Collapsed;
        ExpandedView.Visibility = nextState == IslandState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        // Rim accent for reminders
        if (nextState == IslandState.ReminderHud)
        {
            IslandBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xAA, 0xFB, 0xBF, 0x24));
        }
        else
        {
            IslandBorder.BorderBrush = (System.Windows.Media.Brush)FindResource("IslandRimBrush");
        }

        double targetWidth, targetHeight;
        bool isExpanding = false;

        switch (nextState)
        {
            case IslandState.Compact:
                targetWidth = GetCompactWidth();
                targetHeight = 40;
                break;
            case IslandState.VolumeHud:
                targetWidth = 276;
                targetHeight = 48;
                isExpanding = true;
                break;
            case IslandState.PowerHud:
                targetWidth = 290;
                targetHeight = 56;
                isExpanding = true;
                break;
            case IslandState.ReminderHud:
                targetWidth = 376;
                targetHeight = 92;
                isExpanding = true;
                break;
            case IslandState.Expanded:
            default:
                targetWidth = 426;
                targetHeight = GetExpandedHeight();
                isExpanding = true;
                break;
        }

        AnimateIslandSize(targetWidth, targetHeight, isExpanding);

        // Subtle fade-in for active view
        UIElement activeElement = nextState switch
        {
            IslandState.VolumeHud => VolumeHudView,
            IslandState.PowerHud => PowerHudView,
            IslandState.ReminderHud => ReminderHudView,
            IslandState.Expanded => ExpandedView,
            _ => CompactView
        };

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        activeElement.BeginAnimation(OpacityProperty, fade);
    }

    private void AnimateIslandSize(double targetWidth, double targetHeight, bool springOut)
    {
        var duration = TimeSpan.FromMilliseconds(springOut ? 340 : 260);
        IEasingFunction easing = springOut
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 }
            : new CubicEase { EasingMode = EasingMode.EaseOut };

        var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = easing };
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = easing };

        IslandBorder.BeginAnimation(WidthProperty, widthAnim);
        IslandBorder.BeginAnimation(HeightProperty, heightAnim);
    }

    private void IslandBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double h = IslandBorder.ActualHeight;
        double radius = h <= 56 ? h / 2.0 : Math.Min(28, 20 + (h - 56) * 0.04);
        IslandBorder.CornerRadius = new CornerRadius(radius);
    }

    private void IslandBorder_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _hoverLeaveTimer.Stop();
        if (_state == IslandState.Compact && _settingsService.Settings.ExpandOnHover)
        {
            TransitionTo(IslandState.Expanded);
        }
    }

    private void IslandBorder_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_state == IslandState.Expanded && !_isPinned && !IsKeyboardFocusInsideInput())
        {
            _hoverLeaveTimer.Stop();
            _hoverLeaveTimer.Start();
        }
    }

    private void IslandBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_state == IslandState.Compact)
        {
            TransitionTo(IslandState.Expanded);
            Activate();
        }
    }

    private bool IsKeyboardFocusInsideInput()
    {
        return TodoInputBox.IsKeyboardFocusWithin
               || TodoCustomTimeBox.IsKeyboardFocusWithin
               || AiPromptBox.IsKeyboardFocusWithin
               || ApiKeyPasswordBox.IsKeyboardFocusWithin
               || ModelNameBox.IsKeyboardFocusWithin;
    }
    #endregion

    #region Clock, Media, System UI Updaters
    private void UpdateClock()
    {
        var now = DateTime.Now;
        string timeText = now.ToString("HH:mm");
        CompactClockText.Text = timeText;
        SysClockText.Text = timeText;
        SysDateText.Text = now.ToString("ddd, dd MMM yyyy", _idCulture);
    }

    private void UpdateCompactMediaUI()
    {
        var media = _mediaService.CurrentMedia;
        if (media.HasSession)
        {
            CompactIdleDot.Visibility = Visibility.Collapsed;
            if (media.Thumbnail is not null)
            {
                CompactArtImage.Source = media.Thumbnail;
                CompactArtBorder.Visibility = Visibility.Visible;
                CompactEqPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                CompactArtBorder.Visibility = Visibility.Collapsed;
                CompactEqPanel.Visibility = Visibility.Visible;
            }

            if (media.IsPlaying)
            {
                _eqStoryboard?.Begin(this, true);
                EqBar1.Fill = EqBar2.Fill = EqBar3.Fill = (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
            }
            else
            {
                _eqStoryboard?.Stop(this);
                EqBar1.Height = 4; EqBar2.Height = 6; EqBar3.Height = 4;
                EqBar1.Fill = EqBar2.Fill = EqBar3.Fill = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
            }
        }
        else
        {
            CompactArtBorder.Visibility = Visibility.Collapsed;
            CompactEqPanel.Visibility = Visibility.Collapsed;
            CompactIdleDot.Visibility = Visibility.Visible;
            _eqStoryboard?.Stop(this);
        }

        if (_state == IslandState.Compact)
        {
            AnimateIslandSize(GetCompactWidth(), 40, false);
        }
    }

    private void UpdateSystemUI(SystemStatusSnapshot snapshot)
    {
        // Battery
        CompactBatteryPanel.Visibility = snapshot.HasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (snapshot.HasBattery)
        {
            CompactBatteryText.Text = $"{snapshot.BatteryPercent}%";
            double fillWidth = Math.Max(1.5, 11.0 * snapshot.BatteryPercent / 100.0);
            CompactBatteryFill.Width = fillWidth;

            var colorHex = snapshot.IsCharging
                ? "#34D399"
                : snapshot.BatteryPercent <= 20
                    ? "#F87171"
                    : snapshot.BatteryPercent <= 40
                        ? "#FBBF24"
                        : "#F5F5F7";

            CompactBatteryFill.Background = new SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colorHex));
            CompactChargingBolt.Visibility = snapshot.IsPluggedIn ? Visibility.Visible : Visibility.Collapsed;

            SysBatteryPercentText.Text = $"{snapshot.BatteryPercent}%";
            SysBatteryPercentText.Foreground = new SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colorHex));

            if (snapshot.IsCharging)
            {
                SysBatteryStatusText.Text = "Sedang mengisi daya";
            }
            else if (snapshot.IsPluggedIn)
            {
                SysBatteryStatusText.Text = "Terhubung ke daya";
            }
            else if (snapshot.BatteryLifeMinutes.HasValue)
            {
                int hrs = snapshot.BatteryLifeMinutes.Value / 60;
                int mins = snapshot.BatteryLifeMinutes.Value % 60;
                SysBatteryStatusText.Text = hrs > 0 ? $"Sisa ±{hrs}j {mins}m" : $"Sisa ±{mins} menit";
            }
            else
            {
                SysBatteryStatusText.Text = "Mode baterai";
            }
        }
        else
        {
            SysBatteryPercentText.Text = "AC";
            SysBatteryPercentText.Foreground = (System.Windows.Media.Brush)FindResource("AccentBlueBrush");
            SysBatteryStatusText.Text = "Terhubung ke listrik";
        }

        // Volume sliders & labels
        _updatingVolumeSliders = true;
        MediaVolumeSlider.Value = snapshot.IsMuted ? 0 : snapshot.VolumePercent;
        SysVolumeSlider.Value = snapshot.IsMuted ? 0 : snapshot.VolumePercent;
        MediaVolumePercentText.Text = snapshot.IsMuted ? "Mute" : $"{snapshot.VolumePercent}%";
        SysVolumeText.Text = snapshot.IsMuted ? "Mute" : $"{snapshot.VolumePercent}%";
        _updatingVolumeSliders = false;

        var volStroke = snapshot.IsMuted
            ? (System.Windows.Media.Brush)FindResource("AccentRedBrush")
            : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        MediaVolumeIcon.Stroke = volStroke;
    }

    private void ShowVolumeHud(SystemStatusSnapshot snapshot)
    {
        if (!_settingsService.Settings.ShowVolumeHud) return;
        if (_state == IslandState.Expanded || _state == IslandState.ReminderHud) return;

        HudVolumeText.Text = snapshot.IsMuted ? "Mute" : $"{snapshot.VolumePercent}%";
        double barMax = 172.0;
        HudVolumeFill.Width = snapshot.IsMuted ? 0 : Math.Max(0, barMax * snapshot.VolumePercent / 100.0);
        HudVolumeFill.Background = snapshot.IsMuted
            ? (System.Windows.Media.Brush)FindResource("AccentRedBrush")
            : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        HudVolumeIcon.Stroke = HudVolumeFill.Background;

        if (_state != IslandState.VolumeHud)
        {
            TransitionTo(IslandState.VolumeHud);
        }

        _hudAutoHideTimer.Stop();
        _hudAutoHideTimer.Interval = TimeSpan.FromSeconds(1.8);
        _hudAutoHideTimer.Start();
    }

    private void ShowPowerHud(SystemStatusSnapshot snapshot)
    {
        if (!_settingsService.Settings.ShowPowerHud) return;
        if (_state == IslandState.Expanded || _state == IslandState.ReminderHud) return;

        if (snapshot.IsPluggedIn)
        {
            HudPowerTitle.Text = "Mengisi Daya";
            HudPowerSubtitle.Text = "Adapter daya terhubung";
            HudPowerPercent.Text = $"{snapshot.BatteryPercent}%";
            HudPowerPercent.Foreground = (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
            HudPowerBolt.Fill = (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
            HudPowerIconBg.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0x34, 0xD3, 0x99));
        }
        else
        {
            HudPowerTitle.Text = "Mode Baterai";
            HudPowerSubtitle.Text = "Adapter dilepas";
            HudPowerPercent.Text = $"{snapshot.BatteryPercent}%";
            var color = snapshot.BatteryPercent <= 20 ? "#F87171" : "#FBBF24";
            var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
            HudPowerPercent.Foreground = brush;
            HudPowerBolt.Fill = brush;
            HudPowerIconBg.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x26, 0xFB, 0xBF, 0x24));
        }

        TransitionTo(IslandState.PowerHud);
        _hudAutoHideTimer.Stop();
        _hudAutoHideTimer.Interval = TimeSpan.FromSeconds(2.6);
        _hudAutoHideTimer.Start();
    }

    private void ShowReminderHud(TodoItem item)
    {
        _activeReminder = item;
        ReminderAlertTitle.Text = item.Title;

        if (_settingsService.Settings.PlayReminderSound)
        {
            try { SystemSounds.Asterisk.Play(); } catch { }
        }

        Show();
        TransitionTo(IslandState.ReminderHud);

        _hudAutoHideTimer.Stop();
        _hudAutoHideTimer.Interval = TimeSpan.FromSeconds(25);
        _hudAutoHideTimer.Start();
    }
    #endregion

    #region Navigation & Header Actions
    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (PanelMedia is null || PanelTodo is null || PanelAi is null || PanelSystem is null) return;

        PanelMedia.Visibility = TabMedia.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelTodo.Visibility = TabTodo.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelAi.Visibility = TabAi.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSystem.Visibility = TabSystem.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (TabAi.IsChecked == true)
        {
            UpdateAiKeyUI();
        }
        if (TabSystem.IsChecked == true)
        {
            LoadSettingsIntoUI();
        }

        if (_state == IslandState.Expanded)
        {
            AnimateIslandSize(426, GetExpandedHeight(), true);
        }
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        UpdatePinVisual();
    }

    private void UpdatePinVisual()
    {
        CtxPinItem.IsChecked = _isPinned;
        PinIcon.Stroke = _isPinned
            ? (System.Windows.Media.Brush)FindResource("AccentGreenBrush")
            : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        PinIcon.Fill = _isPinned
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0x34, 0xD3, 0x99))
            : System.Windows.Media.Brushes.Transparent;
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = false;
        UpdatePinVisual();
        TransitionTo(IslandState.Compact);
    }
    #endregion

    #region Context Menu Actions
    private void CtxToggleExpand_Click(object sender, RoutedEventArgs e)
    {
        Show();
        TransitionTo(_state == IslandState.Expanded ? IslandState.Compact : IslandState.Expanded);
    }

    private void CtxPin_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = CtxPinItem.IsChecked;
        UpdatePinVisual();
        if (_isPinned && _state != IslandState.Expanded)
        {
            TransitionTo(IslandState.Expanded);
        }
    }

    private void CtxTopmost_Click(object sender, RoutedEventArgs e)
    {
        _settingsService.Settings.AlwaysOnTop = CtxTopmostItem.IsChecked;
        _settingsService.Save();
        ApplyTopmostSetting();
    }

    private void CtxOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        Show();
        TabSystem.IsChecked = true;
        TransitionTo(IslandState.Expanded);
    }

    private void CtxResetPosition_Click(object sender, RoutedEventArgs e)
    {
        PositionTopCenter();
    }

    private void CtxExit_Click(object sender, RoutedEventArgs e)
    {
        ExitApplication();
    }
    #endregion

    #region Media & Volume Controls
    private async void MediaPlayPause_Click(object sender, RoutedEventArgs e) => await _mediaService.PlayPauseAsync();
    private async void MediaNext_Click(object sender, RoutedEventArgs e) => await _mediaService.NextAsync();
    private async void MediaPrev_Click(object sender, RoutedEventArgs e) => await _mediaService.PreviousAsync();

    private void MediaProgressSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingMediaProgress = true;
    }

    private async void MediaProgressSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingMediaProgress) return;
        _isDraggingMediaProgress = false;
        await _mediaService.SeekAsync(MediaProgressSlider.Value);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolumeSliders || _systemService is null) return;
        int pct = (int)Math.Round(e.NewValue);
        _systemService.SetVolumePercent(pct, suppressHud: true);
    }

    private void VolumeMuteToggle_Click(object sender, RoutedEventArgs e)
    {
        _systemService.ToggleMute(suppressHud: true);
    }
    #endregion

    #region To-Do & Reminder Handlers
    private void UpdateTodoBadges()
    {
        int active = _todoService.ActiveCount;
        CompactTodoBadge.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        CompactTodoCountText.Text = active.ToString();

        TabTodoBadge.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        TabTodoCountText.Text = active.ToString();

        TodoEmptyText.Visibility = _todoService.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TodoFooterText.Text = active == 0 ? "Semua tugas selesai" : $"{active} tugas aktif";

        if (_state == IslandState.Compact)
        {
            AnimateIslandSize(GetCompactWidth(), 40, false);
        }
    }

    private DateTime? ResolveSelectedReminderTime()
    {
        if (Rem5m.IsChecked == true) return DateTime.Now.AddMinutes(5);
        if (Rem15m.IsChecked == true) return DateTime.Now.AddMinutes(15);
        if (Rem30m.IsChecked == true) return DateTime.Now.AddMinutes(30);
        if (Rem1h.IsChecked == true) return DateTime.Now.AddHours(1);
        if (RemCustom.IsChecked == true)
        {
            string raw = TodoCustomTimeBox.Text.Trim();
            if (TimeSpan.TryParseExact(raw, [@"hh\:mm", @"h\:mm"], CultureInfo.InvariantCulture, out var tod))
            {
                var target = DateTime.Today.Add(tod);
                if (target <= DateTime.Now)
                {
                    target = target.AddDays(1);
                }
                return target;
            }
        }
        return null;
    }

    private void TodoCustomTimeBox_GotFocus(object sender, RoutedEventArgs e)
    {
        RemCustom.IsChecked = true;
    }

    private void TodoInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TodoAdd_Click(sender, e);
            e.Handled = true;
        }
    }

    private void TodoAdd_Click(object sender, RoutedEventArgs e)
    {
        string title = TodoInputBox.Text.Trim();
        if (string.IsNullOrEmpty(title)) return;

        var reminderAt = ResolveSelectedReminderTime();
        _todoService.Add(title, reminderAt);

        TodoInputBox.Clear();
        TodoCustomTimeBox.Clear();
        RemNone.IsChecked = true;
        UpdateTodoBadges();
    }

    private void TodoItemToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TodoItem item })
        {
            _todoService.ToggleComplete(item);
            UpdateTodoBadges();
        }
    }

    private void TodoItemDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TodoItem item })
        {
            _todoService.Remove(item);
            UpdateTodoBadges();
        }
    }

    private void TodoClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        _todoService.ClearCompleted();
        UpdateTodoBadges();
    }

    private void ReminderDismiss_Click(object sender, RoutedEventArgs e)
    {
        _activeReminder = null;
        TransitionTo(IslandState.Compact);
    }

    private void ReminderSnooze_Click(object sender, RoutedEventArgs e)
    {
        if (_activeReminder is not null)
        {
            _todoService.Snooze(_activeReminder, TimeSpan.FromMinutes(5));
            _activeReminder = null;
        }
        TransitionTo(IslandState.Compact);
    }

    private void ReminderComplete_Click(object sender, RoutedEventArgs e)
    {
        if (_activeReminder is not null)
        {
            _todoService.MarkDone(_activeReminder);
            _activeReminder = null;
            UpdateTodoBadges();
        }
        TransitionTo(IslandState.Compact);
    }
    #endregion

    #region Ask AI (Gemini) Handlers
    private void UpdateAiKeyUI()
    {
        bool hasKey = !string.IsNullOrWhiteSpace(_settingsService.GetGeminiApiKey());
        AiNoKeyPanel.Visibility = hasKey ? Visibility.Collapsed : Visibility.Visible;
        AiScrollViewer.Visibility = hasKey ? Visibility.Visible : Visibility.Collapsed;
        AiEmptyHintText.Visibility = hasKey && _chatMessages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AiOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        TabSystem.IsChecked = true;
    }

    private void AiPromptBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            AiSend_Click(sender, e);
        }
    }

    private async void AiSend_Click(object sender, RoutedEventArgs e)
    {
        string prompt = AiPromptBox.Text.Trim();
        if (string.IsNullOrEmpty(prompt)) return;

        string apiKey = _settingsService.GetGeminiApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            UpdateAiKeyUI();
            return;
        }

        _aiCts?.Cancel();
        _aiCts = new CancellationTokenSource();

        _chatMessages.Add(new ChatMessage { Role = "user", Text = prompt });
        AiPromptBox.Clear();
        AiEmptyHintText.Visibility = Visibility.Collapsed;
        AiScrollViewer.ScrollToEnd();

        AiLoadingPanel.Visibility = Visibility.Visible;
        AiSendButton.IsEnabled = false;

        try
        {
            string reply = await _geminiService.AskAsync(
                apiKey,
                _settingsService.Settings.GeminiModel,
                _chatMessages,
                _aiCts.Token);

            _chatMessages.Add(new ChatMessage { Role = "assistant", Text = reply });
        }
        catch (OperationCanceledException)
        {
            // Ignored
        }
        catch (Exception ex)
        {
            _chatMessages.Add(new ChatMessage { Role = "error", Text = ex.Message });
        }
        finally
        {
            AiLoadingPanel.Visibility = Visibility.Collapsed;
            AiSendButton.IsEnabled = true;
            AiScrollViewer.ScrollToEnd();
        }
    }

    private void AiClearChat_Click(object sender, RoutedEventArgs e)
    {
        _aiCts?.Cancel();
        _chatMessages.Clear();
        UpdateAiKeyUI();
    }

    private void AiCopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string text } && !string.IsNullOrEmpty(text))
        {
            try
            {
                System.Windows.Clipboard.SetText(text);
            }
            catch { }
        }
    }
    #endregion

    #region Settings Handlers
    private void LoadSettingsIntoUI()
    {
        var s = _settingsService.Settings;
        string key = _settingsService.GetGeminiApiKey();
        ApiKeyPasswordBox.Password = key;
        ApiKeyStatusText.Text = string.IsNullOrWhiteSpace(key) ? "Belum diisi" : "Tersimpan & terenkripsi";
        ApiKeyStatusText.Foreground = string.IsNullOrWhiteSpace(key)
            ? (System.Windows.Media.Brush)FindResource("TextMutedBrush")
            : (System.Windows.Media.Brush)FindResource("AccentGreenBrush");

        ModelNameBox.Text = s.GeminiModel;
        ModelChipFlash.IsChecked = s.GeminiModel == "gemini-2.5-flash";
        ModelChipPro.IsChecked = s.GeminiModel == "gemini-2.5-pro";
        ModelChipFlash20.IsChecked = s.GeminiModel == "gemini-2.0-flash";

        ChkExpandOnHover.IsChecked = s.ExpandOnHover;
        ChkAlwaysOnTop.IsChecked = s.AlwaysOnTop;
        ChkShowHud.IsChecked = s.ShowVolumeHud && s.ShowPowerHud;
        ChkReminderSound.IsChecked = s.PlayReminderSound;
    }

    private void ModelChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string model })
        {
            ModelNameBox.Text = model;
        }
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _settingsService.SetGeminiApiKey(ApiKeyPasswordBox.Password);
        var s = _settingsService.Settings;
        s.GeminiModel = string.IsNullOrWhiteSpace(ModelNameBox.Text) ? "gemini-2.5-flash" : ModelNameBox.Text.Trim();
        s.ExpandOnHover = ChkExpandOnHover.IsChecked == true;
        s.AlwaysOnTop = ChkAlwaysOnTop.IsChecked == true;
        s.ShowVolumeHud = ChkShowHud.IsChecked == true;
        s.ShowPowerHud = ChkShowHud.IsChecked == true;
        s.PlayReminderSound = ChkReminderSound.IsChecked == true;
        _settingsService.Save();

        ApplyTopmostSetting();
        LoadSettingsIntoUI();
        UpdateAiKeyUI();

        SettingsSavedFeedback.Visibility = Visibility.Visible;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            SettingsSavedFeedback.Visibility = Visibility.Collapsed;
            timer.Stop();
        };
        timer.Start();
    }
    #endregion

    #region Win32 Helpers
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
    #endregion
}

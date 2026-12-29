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
using System.Windows.Media.Imaging;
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
        BrightnessHud,
        CapsLockHud,
        MicHud,
        PowerHud,
        NotificationHud,
        ReminderHud,
        Expanded
    }

    private const double CompactMinWidth = 176;
    private const double CompactMaxWidth = 580;
    private const double ExpandedWidth = 420;
    private const double ExpandedHeight = 304;
    private const string DefaultModel = "gemini-3.5-flash-lite";
    private const int ScrollThreshold = 100;
    private const int ScrollCooldownMs = 260;
    private const int ScrollResetMs = 220;
    private static readonly System.Windows.Media.Color DefaultAccentColor = System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8);

    private readonly SettingsService _settingsService;
    private readonly MediaService _mediaService;
    private readonly LyricsService _lyricsService;
    private readonly SystemStatusService _systemService;
    private readonly HardwareHudService _hardwareHudService;
    private readonly WindowsOsdService _windowsOsdService;
    private readonly NotificationService _notificationService;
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
    private ImageSource? _lastAccentThumbnail;

    private bool _isPinned;
    private bool _isDraggingMediaProgress;
    private bool _updatingVolumeSliders;
    private bool _allowClose;

    // Scroll tab-switch accumulator & cooldown
    private int _scrollDeltaAccum;
    private long _lastScrollEventMs;
    private long _lastTabSwitchMs;
    private int _pendingTabDirection;
    private int _lastTabIndex;

    public MainWindow()
    {
        InitializeComponent();

        _settingsService = new SettingsService();
        _mediaService = new MediaService(Dispatcher);
        _lyricsService = new LyricsService(_settingsService.AppDataFolder);
        _systemService = new SystemStatusService(Dispatcher);
        _hardwareHudService = new HardwareHudService(Dispatcher, _settingsService.AppDataFolder);
        _windowsOsdService = new WindowsOsdService(Dispatcher);
        _notificationService = new NotificationService(Dispatcher);
        _todoService = new TodoService(_settingsService.AppDataFolder, Dispatcher);
        _geminiService = new GeminiService();

        PanelMedia.DataContext = _mediaService.CurrentMedia;
        TodoItemsList.ItemsSource = _todoService.Items;
        AiMessagesList.ItemsSource = _chatMessages;

        _mediaService.MediaUpdated += (_, _) => UpdateCompactMediaUI();
        _mediaService.CurrentMedia.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MediaInfo.Position))
            {
                _lyricsService.UpdatePosition(_mediaService.CurrentMedia.Position);
            }
        };
        _lyricsService.CurrentLineChanged += (_, line) => Dispatcher.BeginInvoke(() => UpdateLyricUI(line));

        _systemService.StatusUpdated += (_, snapshot) => UpdateSystemUI(snapshot);
        _systemService.VolumeHudRequested += (_, snapshot) => ShowVolumeHud(snapshot);
        _systemService.PowerHudRequested += (_, snapshot) => ShowPowerHud(snapshot);

        _hardwareHudService.BrightnessChanged += (_, percent) => ShowBrightnessHud(percent);
        _hardwareHudService.CapsLockChanged += (_, isOn) => ShowCapsLockHud(isOn);
        _hardwareHudService.MicMuteChanged += (_, isMuted) => ShowMicHud(isMuted);

        _notificationService.NotificationReceived += (_, notif) => ShowNotificationHud(notif);
        _notificationService.StatusChanged += (_, status) => Dispatcher.BeginInvoke(() => UpdateNotificationStatusUI(status));

        // Existing To-Do reminder wiring untouched
        _todoService.ReminderDue += (_, item) => ShowReminderHud(item);
        _todoService.ItemsChanged += (_, _) => UpdateTodoState();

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
            if (_state is IslandState.VolumeHud or IslandState.BrightnessHud or IslandState.CapsLockHud
                or IslandState.MicHud or IslandState.PowerHud or IslandState.NotificationHud or IslandState.ReminderHud)
            {
                TransitionTo(IslandBorder.IsMouseOver && _settingsService.Settings.ExpandOnHover
                    ? IslandState.Expanded
                    : IslandState.Compact);
            }
        };

        _lyricsService.SetEnabled(_settingsService.Settings.ShowLyrics);
        BuildEqualizerStoryboard();
        BuildTrayIcon();
        LoadSettingsIntoUI();
        UpdateClock();
        UpdateSystemUI(_systemService.Current);
        UpdateTodoState();
        UpdateAiKeyUI();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        PositionTopCenter();
        ApplyTopmostSetting();
        ApplyOsdAndNotificationSettings();
        _clockTimer.Start();
        await _mediaService.InitializeAsync();
        UpdateCompactMediaUI();
        await _notificationService.InitializeAsync();
        UpdateNotificationStatusUI(_notificationService.AccessStatusText);
    }

    private void Window_SourceInitialized(object sender, EventArgs e)
    {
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

        // Restore native Windows OSD & notification banner state cleanly on exit
        _windowsOsdService.Dispose();
        if (_settingsService.Settings.TakeoverNotifications && _settingsService.Settings.PreviousToastEnabled.HasValue)
        {
            _notificationService.SetBannerTakeover(false, _settingsService.Settings.PreviousToastEnabled);
        }

        _aiCts?.Cancel();
        _clockTimer.Stop();
        _hoverLeaveTimer.Stop();
        _hudAutoHideTimer.Stop();
        _eqStoryboard?.Stop();
        _mediaService.Dispose();
        _lyricsService.Dispose();
        _systemService.Dispose();
        _hardwareHudService.Dispose();
        _notificationService.Dispose();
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
            return;
        }

        if (_state == IslandState.Expanded && !IsKeyboardFocusInsideInput())
        {
            switch (e.Key)
            {
                case Key.Left:
                    StepTab(-1);
                    e.Handled = true;
                    break;
                case Key.Right:
                    StepTab(1);
                    e.Handled = true;
                    break;
                case Key.D1:
                case Key.NumPad1:
                    SelectTabIndex(0);
                    e.Handled = true;
                    break;
                case Key.D2:
                case Key.NumPad2:
                    SelectTabIndex(1);
                    e.Handled = true;
                    break;
                case Key.D3:
                case Key.NumPad3:
                    SelectTabIndex(2);
                    e.Handled = true;
                    break;
                case Key.D4:
                case Key.NumPad4:
                    SelectTabIndex(3);
                    e.Handled = true;
                    break;
            }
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

    private void ApplyOsdAndNotificationSettings()
    {
        var s = _settingsService.Settings;
        _windowsOsdService.SetEnabled(s.HideWindowsOsd);
        _lyricsService.SetEnabled(s.ShowLyrics);
        MediaLyricBorder.Visibility = s.ShowLyrics ? Visibility.Visible : Visibility.Collapsed;

        if (s.TakeoverNotifications)
        {
            s.PreviousToastEnabled = _notificationService.SetBannerTakeover(true, s.PreviousToastEnabled);
            _settingsService.Save();
        }
        else if (s.PreviousToastEnabled.HasValue)
        {
            s.PreviousToastEnabled = _notificationService.SetBannerTakeover(false, s.PreviousToastEnabled);
            _settingsService.Save();
        }
    }

    #region Dynamic Accent Color
    private void UpdateAccentFromThumbnail(ImageSource? thumbnail)
    {
        if (ReferenceEquals(thumbnail, _lastAccentThumbnail)) return;
        _lastAccentThumbnail = thumbnail;

        var accent = thumbnail is BitmapSource bmp
            ? ExtractMutedAccentColor(bmp)
            : DefaultAccentColor;

        ApplyAccentColor(accent);
    }

    private static System.Windows.Media.Color ExtractMutedAccentColor(BitmapSource bitmap)
    {
        try
        {
            var scaled = new TransformedBitmap(bitmap, new ScaleTransform(
                16.0 / Math.Max(1, bitmap.PixelWidth),
                16.0 / Math.Max(1, bitmap.PixelHeight)));
            var formatted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int width = formatted.PixelWidth;
            int height = formatted.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[stride * height];
            formatted.CopyPixels(pixels, stride, 0);

            double sumR = 0, sumG = 0, sumB = 0, weightSum = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];
                byte a = pixels[i + 3];
                if (a < 180) continue;

                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                double sat = max == 0 ? 0 : (max - min) / (double)max;
                double luma = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                if (luma < 0.12 || luma > 0.92) continue;

                double w = 0.25 + sat;
                sumR += r * w;
                sumG += g * w;
                sumB += b * w;
                weightSum += w;
            }

            if (weightSum <= 0) return DefaultAccentColor;

            double avgR = sumR / weightSum;
            double avgG = sumG / weightSum;
            double avgB = sumB / weightSum;

            double gray = 0.299 * avgR + 0.587 * avgG + 0.114 * avgB;
            double rOut = gray + (avgR - gray) * 0.45;
            double gOut = gray + (avgG - gray) * 0.45;
            double bOut = gray + (avgB - gray) * 0.45;

            double outLuma = 0.299 * rOut + 0.587 * gOut + 0.114 * bOut;
            if (outLuma < 145)
            {
                double lift = (145 - outLuma) * 0.85;
                rOut += lift;
                gOut += lift;
                bOut += lift;
            }

            return System.Windows.Media.Color.FromRgb(
                (byte)Math.Clamp(rOut, 95, 225),
                (byte)Math.Clamp(gOut, 95, 225),
                (byte)Math.Clamp(bOut, 95, 225));
        }
        catch
        {
            return DefaultAccentColor;
        }
    }

    private void ApplyAccentColor(System.Windows.Media.Color accent)
    {
        var resources = System.Windows.Application.Current.Resources;
        resources["AccentColor"] = accent;
        resources["AccentBrush"] = new SolidColorBrush(accent);
        resources["AccentTintBrush"] = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, accent.R, accent.G, accent.B));
        resources["AccentBorderBrush"] = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x60, accent.R, accent.G, accent.B));
    }
    #endregion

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

        using var pillBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 16, 16, 20));
        g.FillEllipse(pillBrush, 2, 8, 12, 16);
        g.FillEllipse(pillBrush, 18, 8, 12, 16);
        g.FillRectangle(pillBrush, 8, 8, 16, 16);

        using var dotBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 148, 163, 184));
        g.FillEllipse(dotBrush, 9, 13, 6, 6);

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
        var media = _mediaService.CurrentMedia;
        bool showLyric = _settingsService.Settings.ShowLyrics
                         && media.HasSession
                         && media.IsPlaying
                         && !string.IsNullOrWhiteSpace(CompactLyricText.Text);

        if (showLyric)
        {
            double textWidth = MeasureCompactTextWidth(CompactLyricText.Text);
            double leftChrome = 12 + 28; // margin + art/eq + gap
            double rightChrome = _systemService.Current.HasBattery ? 68 : 14;
            double desired = leftChrome + textWidth + rightChrome + 16;
            return Math.Clamp(desired, 220, CompactMaxWidth);
        }

        double baseW = CompactMinWidth;
        if (media.HasSession) baseW += 28;
        if (!_systemService.Current.HasBattery) baseW -= 52;
        return Math.Max(140, baseW);
    }

    private double MeasureCompactTextWidth(string text)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var typeface = new Typeface(
                CompactLyricText.FontFamily,
                CompactLyricText.FontStyle,
                CompactLyricText.FontWeight,
                CompactLyricText.FontStretch);
            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight,
                typeface,
                CompactLyricText.FontSize,
                System.Windows.Media.Brushes.White,
                dpi.PixelsPerDip);
            return formatted.WidthIncludingTrailingWhitespace;
        }
        catch
        {
            return text.Length * 6.5;
        }
    }

    private void TransitionTo(IslandState nextState)
    {
        _state = nextState;

        bool isHardwareHud = nextState is IslandState.VolumeHud or IslandState.BrightnessHud;
        _windowsOsdService.SetHudActive(isHardwareHud);

        if (nextState is IslandState.Compact or IslandState.Expanded)
        {
            _hudAutoHideTimer.Stop();
        }

        CompactView.Visibility = nextState == IslandState.Compact ? Visibility.Visible : Visibility.Collapsed;
        VolumeHudView.Visibility = nextState == IslandState.VolumeHud ? Visibility.Visible : Visibility.Collapsed;
        BrightnessHudView.Visibility = nextState == IslandState.BrightnessHud ? Visibility.Visible : Visibility.Collapsed;
        CapsLockHudView.Visibility = nextState == IslandState.CapsLockHud ? Visibility.Visible : Visibility.Collapsed;
        MicHudView.Visibility = nextState == IslandState.MicHud ? Visibility.Visible : Visibility.Collapsed;
        PowerHudView.Visibility = nextState == IslandState.PowerHud ? Visibility.Visible : Visibility.Collapsed;
        NotificationHudView.Visibility = nextState == IslandState.NotificationHud ? Visibility.Visible : Visibility.Collapsed;
        ReminderHudView.Visibility = nextState == IslandState.ReminderHud ? Visibility.Visible : Visibility.Collapsed;
        ExpandedView.Visibility = nextState == IslandState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        IslandBorder.BorderBrush = nextState is IslandState.ReminderHud or IslandState.NotificationHud
            ? (System.Windows.Media.Brush)FindResource("AccentBorderBrush")
            : (System.Windows.Media.Brush)FindResource("IslandRimBrush");

        double targetWidth, targetHeight;
        bool isExpanding = false;

        switch (nextState)
        {
            case IslandState.Compact:
                targetWidth = GetCompactWidth();
                targetHeight = 38;
                break;
            case IslandState.VolumeHud:
            case IslandState.BrightnessHud:
                targetWidth = 256;
                targetHeight = 42;
                isExpanding = true;
                break;
            case IslandState.CapsLockHud:
            case IslandState.MicHud:
                targetWidth = 224;
                targetHeight = 40;
                isExpanding = true;
                break;
            case IslandState.PowerHud:
                targetWidth = 276;
                targetHeight = 52;
                isExpanding = true;
                break;
            case IslandState.NotificationHud:
                targetWidth = 348;
                targetHeight = 68;
                isExpanding = true;
                break;
            case IslandState.ReminderHud:
                targetWidth = 344;
                targetHeight = 96;
                isExpanding = true;
                break;
            case IslandState.Expanded:
            default:
                targetWidth = ExpandedWidth;
                targetHeight = ExpandedHeight;
                isExpanding = true;
                break;
        }

        AnimateIslandSize(targetWidth, targetHeight, isExpanding);

        UIElement activeElement = nextState switch
        {
            IslandState.VolumeHud => VolumeHudView,
            IslandState.BrightnessHud => BrightnessHudView,
            IslandState.CapsLockHud => CapsLockHudView,
            IslandState.MicHud => MicHudView,
            IslandState.PowerHud => PowerHudView,
            IslandState.NotificationHud => NotificationHudView,
            IslandState.ReminderHud => ReminderHudView,
            IslandState.Expanded => ExpandedView,
            _ => CompactView
        };

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        activeElement.BeginAnimation(OpacityProperty, fade);
    }

    private void AnimateIslandSize(double targetWidth, double targetHeight, bool springOut)
    {
        var duration = TimeSpan.FromMilliseconds(springOut ? 320 : 240);
        IEasingFunction easing = springOut
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.14 }
            : new CubicEase { EasingMode = EasingMode.EaseOut };

        IslandBorder.BeginAnimation(WidthProperty, new DoubleAnimation(targetWidth, duration) { EasingFunction = easing });
        IslandBorder.BeginAnimation(HeightProperty, new DoubleAnimation(targetHeight, duration) { EasingFunction = easing });
    }

    private void IslandBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double h = IslandBorder.ActualHeight;
        double radius = h <= 52 ? h / 2.0 : 24;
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

    // Scroll wheel tab switching ONLY inside the top tab bar (content areas scroll naturally)
    private void TabBarGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_state != IslandState.Expanded) return;

        long now = Environment.TickCount64;
        if (now - _lastScrollEventMs > ScrollResetMs)
        {
            _scrollDeltaAccum = 0;
        }
        _lastScrollEventMs = now;

        if ((_scrollDeltaAccum > 0 && e.Delta < 0) || (_scrollDeltaAccum < 0 && e.Delta > 0))
        {
            _scrollDeltaAccum = 0;
        }

        _scrollDeltaAccum += e.Delta;
        e.Handled = true;

        if (now - _lastTabSwitchMs < ScrollCooldownMs) return;

        if (Math.Abs(_scrollDeltaAccum) >= ScrollThreshold)
        {
            int dir = _scrollDeltaAccum < 0 ? 1 : -1;
            _scrollDeltaAccum = 0;
            _lastTabSwitchMs = now;
            StepTab(dir);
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

    #region Tab Navigation Helpers
    private int GetCurrentTabIndex()
    {
        if (TabTodo.IsChecked == true) return 1;
        if (TabAi.IsChecked == true) return 2;
        if (TabSystem.IsChecked == true) return 3;
        return 0;
    }

    private void SelectTabIndex(int index)
    {
        switch (index)
        {
            case 0: TabMedia.IsChecked = true; break;
            case 1: TabTodo.IsChecked = true; break;
            case 2: TabAi.IsChecked = true; break;
            case 3: TabSystem.IsChecked = true; break;
        }
    }

    private void StepTab(int delta)
    {
        _pendingTabDirection = delta >= 0 ? 1 : -1;
        int next = (GetCurrentTabIndex() + delta + 4) % 4;
        SelectTabIndex(next);
    }
    #endregion

    #region Clock, Media, Lyrics, System UI Updaters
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
        UpdateAccentFromThumbnail(media.HasSession ? media.Thumbnail : null);
        _lyricsService.UpdateTrack(media.Title, media.Artist, media.Duration, media.HasSession);
        _lyricsService.UpdatePosition(media.Position);

        if (media.HasSession)
        {
            CompactIdleDot.Visibility = Visibility.Collapsed;
            if (media.Thumbnail is not null)
            {
                CompactArtBrush.ImageSource = media.Thumbnail;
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
                EqBar1.Opacity = EqBar2.Opacity = EqBar3.Opacity = 1.0;
            }
            else
            {
                _eqStoryboard?.Stop(this);
                EqBar1.Height = 4; EqBar2.Height = 6; EqBar3.Height = 4;
                EqBar1.Opacity = EqBar2.Opacity = EqBar3.Opacity = 0.45;
            }
        }
        else
        {
            CompactArtBorder.Visibility = Visibility.Collapsed;
            CompactEqPanel.Visibility = Visibility.Collapsed;
            CompactIdleDot.Visibility = Visibility.Visible;
            _eqStoryboard?.Stop(this);
        }

        UpdateLyricUI(_lyricsService.CurrentLine);
    }

    private void UpdateLyricUI(string line)
    {
        var media = _mediaService.CurrentMedia;
        bool enabled = _settingsService.Settings.ShowLyrics;
        MediaLyricBorder.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        if (!enabled)
        {
            CompactLyricText.Text = string.Empty;
            CompactLyricText.Visibility = Visibility.Collapsed;
            CompactClockText.Visibility = Visibility.Visible;
            if (_state == IslandState.Compact)
            {
                AnimateIslandSize(GetCompactWidth(), 38, false);
            }
            return;
        }

        string display = !string.IsNullOrWhiteSpace(line)
            ? line
            : media.HasSession ? media.Title : "Tidak ada lirik";

        MediaLyricText.Text = display;

        bool showLyricInPill = media.HasSession && media.IsPlaying && !string.IsNullOrWhiteSpace(display);
        CompactLyricText.Text = showLyricInPill ? display : string.Empty;
        CompactLyricText.Visibility = showLyricInPill ? Visibility.Visible : Visibility.Collapsed;
        CompactClockText.Visibility = showLyricInPill ? Visibility.Collapsed : Visibility.Visible;

        if (_state == IslandState.Compact)
        {
            var widthAnim = new DoubleAnimation(GetCompactWidth(), TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            IslandBorder.BeginAnimation(WidthProperty, widthAnim);
            IslandBorder.BeginAnimation(HeightProperty, new DoubleAnimation(38, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    private void UpdateSystemUI(SystemStatusSnapshot snapshot)
    {
        CompactBatteryPanel.Visibility = snapshot.HasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (snapshot.HasBattery)
        {
            CompactBatteryText.Text = $"{snapshot.BatteryPercent}%";
            CompactBatteryFill.Width = Math.Max(1.5, 11.0 * snapshot.BatteryPercent / 100.0);
            CompactChargingBolt.Visibility = snapshot.IsPluggedIn ? Visibility.Visible : Visibility.Collapsed;

            SysBatteryPercentText.Text = $"{snapshot.BatteryPercent}%";
            if (snapshot.IsCharging)
                SysBatteryStatusText.Text = "Mengisi daya";
            else if (snapshot.IsPluggedIn)
                SysBatteryStatusText.Text = "Terhubung daya";
            else if (snapshot.BatteryLifeMinutes.HasValue)
            {
                int hrs = snapshot.BatteryLifeMinutes.Value / 60;
                int mins = snapshot.BatteryLifeMinutes.Value % 60;
                SysBatteryStatusText.Text = hrs > 0 ? $"Sisa ±{hrs}j {mins}m" : $"Sisa ±{mins}m";
            }
            else
                SysBatteryStatusText.Text = "Mode baterai";
        }
        else
        {
            SysBatteryPercentText.Text = "AC";
            SysBatteryStatusText.Text = "Terhubung listrik";
        }

        _updatingVolumeSliders = true;
        MediaVolumeSlider.Value = snapshot.IsMuted ? 0 : snapshot.VolumePercent;
        SysVolumeSlider.Value = snapshot.IsMuted ? 0 : snapshot.VolumePercent;
        MediaVolumePercentText.Text = snapshot.IsMuted ? "Mute" : $"{snapshot.VolumePercent}%";
        SysVolumeText.Text = snapshot.IsMuted ? "Mute" : $"{snapshot.VolumePercent}%";
        _updatingVolumeSliders = false;

        MediaVolumeIcon.Opacity = snapshot.IsMuted ? 0.45 : 1.0;
    }

    private void ShowTransientHud(IslandState state, double seconds)
    {
        if (_state == IslandState.Expanded || _state == IslandState.ReminderHud) return;
        if (_state != state)
        {
            TransitionTo(state);
        }
        _hudAutoHideTimer.Stop();
        _hudAutoHideTimer.Interval = TimeSpan.FromSeconds(seconds);
        _hudAutoHideTimer.Start();
    }

    private void ShowVolumeHud(SystemStatusSnapshot snapshot)
    {
        if (!_settingsService.Settings.ShowVolumeHud) return;
        HudVolumeText.Text = snapshot.IsMuted ? "Mute" : $"{snapshot.VolumePercent}%";
        HudVolumeFill.Width = snapshot.IsMuted ? 0 : Math.Max(0, 152.0 * snapshot.VolumePercent / 100.0);
        HudVolumeIcon.Opacity = snapshot.IsMuted ? 0.45 : 1.0;
        ShowTransientHud(IslandState.VolumeHud, 1.5);
    }

    private void ShowBrightnessHud(int percent)
    {
        if (!_settingsService.Settings.ShowVolumeHud) return;
        HudBrightnessText.Text = $"{percent}%";
        HudBrightnessFill.Width = Math.Max(0, 152.0 * Math.Clamp(percent, 0, 100) / 100.0);
        ShowTransientHud(IslandState.BrightnessHud, 1.5);
    }

    private void ShowCapsLockHud(bool isOn)
    {
        if (!_settingsService.Settings.ShowVolumeHud) return;
        HudCapsStateText.Text = isOn ? "Aktif" : "Mati";
        HudCapsBadge.Opacity = isOn ? 1.0 : 0.55;
        ShowTransientHud(IslandState.CapsLockHud, 1.5);
    }

    private void ShowMicHud(bool isMuted)
    {
        if (!_settingsService.Settings.ShowVolumeHud) return;
        HudMicStateText.Text = isMuted ? "Dibisukan" : "Aktif";
        HudMicBadge.Opacity = isMuted ? 0.55 : 1.0;
        HudMicIcon.Opacity = isMuted ? 0.45 : 1.0;
        ShowTransientHud(IslandState.MicHud, 1.5);
    }

    private void ShowPowerHud(SystemStatusSnapshot snapshot)
    {
        if (!_settingsService.Settings.ShowPowerHud) return;
        HudPowerTitle.Text = snapshot.IsPluggedIn ? "Mengisi Daya" : "Mode Baterai";
        HudPowerSubtitle.Text = snapshot.IsPluggedIn ? "Adapter terhubung" : "Adapter dilepas";
        HudPowerPercent.Text = $"{snapshot.BatteryPercent}%";
        ShowTransientHud(IslandState.PowerHud, 2.2);
    }

    private void ShowNotificationHud(IslandNotification notif)
    {
        HudNotifAppText.Text = (string.IsNullOrWhiteSpace(notif.AppName) ? "SISTEM" : notif.AppName).ToUpperInvariant();
        HudNotifTitleText.Text = string.IsNullOrWhiteSpace(notif.Title) ? notif.AppName : notif.Title;
        HudNotifBodyText.Text = string.IsNullOrWhiteSpace(notif.Body) ? "Notifikasi baru" : notif.Body;
        ShowTransientHud(IslandState.NotificationHud, 4.2);
    }

    private void NotificationHud_Click(object sender, MouseButtonEventArgs e)
    {
        _hudAutoHideTimer.Stop();
        TransitionTo(IslandState.Compact);
        e.Handled = true;
    }

    private void NotificationDismiss_Click(object sender, RoutedEventArgs e)
    {
        _hudAutoHideTimer.Stop();
        TransitionTo(IslandState.Compact);
        e.Handled = true;
    }

    private void UpdateNotificationStatusUI(string status)
    {
        NotifStatusText.Text = status;
        BtnOpenNotifSettings.Visibility = !_notificationService.IsAllowed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenNotifSettings_Click(object sender, RoutedEventArgs e)
    {
        NotificationService.OpenWindowsNotificationSettings();
    }

    // Existing To-Do reminder HUD untouched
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

        int nextIndex = GetCurrentTabIndex();
        int direction = _pendingTabDirection != 0
            ? _pendingTabDirection
            : nextIndex >= _lastTabIndex ? 1 : -1;
        _pendingTabDirection = 0;
        _lastTabIndex = nextIndex;

        PanelMedia.Visibility = nextIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelTodo.Visibility = nextIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelAi.Visibility = nextIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelSystem.Visibility = nextIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

        UIElement activePanel = nextIndex switch
        {
            1 => PanelTodo,
            2 => PanelAi,
            3 => PanelSystem,
            _ => PanelMedia
        };
        TranslateTransform activeTransform = nextIndex switch
        {
            1 => TransTodo,
            2 => TransAi,
            3 => TransSystem,
            _ => TransMedia
        };

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        activeTransform.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(direction * 26.0, 0.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        activePanel.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        if (nextIndex == 2) UpdateAiKeyUI();
        if (nextIndex == 3) LoadSettingsIntoUI();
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
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        PinIcon.Fill = _isPinned
            ? (System.Windows.Media.Brush)FindResource("AccentTintBrush")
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
        if (_isPinned && _state != IslandState.Expanded) TransitionTo(IslandState.Expanded);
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

    private void CtxResetPosition_Click(object sender, RoutedEventArgs e) => PositionTopCenter();

    private void CtxExit_Click(object sender, RoutedEventArgs e) => ExitApplication();
    #endregion

    #region Media & Volume Controls
    private async void MediaPlayPause_Click(object sender, RoutedEventArgs e) => await _mediaService.PlayPauseAsync();
    private async void MediaNext_Click(object sender, RoutedEventArgs e) => await _mediaService.NextAsync();
    private async void MediaPrev_Click(object sender, RoutedEventArgs e) => await _mediaService.PreviousAsync();

    private void MediaProgressSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _isDraggingMediaProgress = true;

    private async void MediaProgressSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingMediaProgress) return;
        _isDraggingMediaProgress = false;
        await _mediaService.SeekAsync(MediaProgressSlider.Value);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolumeSliders || _systemService is null) return;
        _systemService.SetVolumePercent((int)Math.Round(e.NewValue), suppressHud: true);
    }

    private void VolumeMuteToggle_Click(object sender, RoutedEventArgs e) => _systemService.ToggleMute(suppressHud: true);
    #endregion

    #region To-Do & Reminder Handlers (untouched)
    private void UpdateTodoState()
    {
        int active = _todoService.ActiveCount;
        TodoEmptyText.Visibility = _todoService.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TodoFooterText.Text = active == 0 ? "Semua tugas selesai" : $"{active} tugas aktif";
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
                if (target <= DateTime.Now) target = target.AddDays(1);
                return target;
            }
        }
        return null;
    }

    private void TodoCustomTimeBox_GotFocus(object sender, RoutedEventArgs e) => RemCustom.IsChecked = true;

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

        _todoService.Add(title, ResolveSelectedReminderTime());
        TodoInputBox.Clear();
        TodoCustomTimeBox.Clear();
        RemNone.IsChecked = true;
        UpdateTodoState();
    }

    private void TodoItemToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TodoItem item })
        {
            _todoService.ToggleComplete(item);
            UpdateTodoState();
        }
    }

    private void TodoItemDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TodoItem item })
        {
            _todoService.Remove(item);
            UpdateTodoState();
        }
    }

    private void TodoClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        _todoService.ClearCompleted();
        UpdateTodoState();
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
            UpdateTodoState();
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

    private void AiOpenSettings_Click(object sender, RoutedEventArgs e) => TabSystem.IsChecked = true;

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
        catch (OperationCanceledException) { }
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
            try { System.Windows.Clipboard.SetText(text); } catch { }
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
            : (System.Windows.Media.Brush)FindResource("AccentBrush");

        ModelNameBox.Text = s.GeminiModel;
        ModelChipFlashLite.IsChecked = s.GeminiModel == DefaultModel;
        ModelChipFlash.IsChecked = s.GeminiModel == "gemini-2.5-flash";
        ModelChipPro.IsChecked = s.GeminiModel == "gemini-2.5-pro";

        ChkExpandOnHover.IsChecked = s.ExpandOnHover;
        ChkAlwaysOnTop.IsChecked = s.AlwaysOnTop;
        ChkShowLyrics.IsChecked = s.ShowLyrics;
        ChkShowHud.IsChecked = s.ShowVolumeHud && s.ShowPowerHud;
        ChkHideWinOsd.IsChecked = s.HideWindowsOsd;
        ChkTakeoverNotif.IsChecked = s.TakeoverNotifications;
        ChkReminderSound.IsChecked = s.PlayReminderSound;
        UpdateNotificationStatusUI(_notificationService.AccessStatusText);
    }

    private void ModelChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string model }) ModelNameBox.Text = model;
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _settingsService.SetGeminiApiKey(ApiKeyPasswordBox.Password);
        var s = _settingsService.Settings;
        s.GeminiModel = string.IsNullOrWhiteSpace(ModelNameBox.Text) ? DefaultModel : ModelNameBox.Text.Trim();
        s.ExpandOnHover = ChkExpandOnHover.IsChecked == true;
        s.AlwaysOnTop = ChkAlwaysOnTop.IsChecked == true;
        s.ShowLyrics = ChkShowLyrics.IsChecked == true;
        s.ShowVolumeHud = ChkShowHud.IsChecked == true;
        s.ShowPowerHud = ChkShowHud.IsChecked == true;
        s.HideWindowsOsd = ChkHideWinOsd.IsChecked == true;
        s.TakeoverNotifications = ChkTakeoverNotif.IsChecked == true;
        s.PlayReminderSound = ChkReminderSound.IsChecked == true;
        _settingsService.Save();

        ApplyTopmostSetting();
        ApplyOsdAndNotificationSettings();
        UpdateCompactMediaUI();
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

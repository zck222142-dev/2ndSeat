using System;
using System.Collections.Generic;
using System.Linq;
using System.Media;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SecondSeat.Brains;
using SecondSeat.Core;
using SecondSeat.Services;

namespace SecondSeat.UI
{
    /// <summary>
    /// The 2nd|Seat window: one scrolling page. Big drive status and buttons on top,
    /// then speed / gap, live numbers, key binds and the input test.
    /// </summary>
    public sealed class MainWindow : Window
    {
        private readonly Settings _settings = Settings.Load();
        private readonly Engine _engine;
        private HotkeyManager _hotkeys;
        private List<string> _failedBinds = new List<string>();

        // Status widgets
        private TextBlock _gameLabel;
        private Ellipse _gameDot;
        private TextBlock _modeText, _modeDetail;
        private Border _modeCard;
        private Button _laneBtn, _fullBtn, _recordBtn;
        private TextBlock _recordText;
        private TextBlock _speedValue, _gapValue, _liveText;
        private StackPanel _banners;
        private Border _updateBanner;
        private TextBlock _updateCheckText;
        private StackPanel _bindList;
        private TextBlock _testOutput;
        private TextBlock _mapStatus, _mapReadout, _mapNotes;
        private Button _mapBuildBtn;
        private LaneView _laneView;
        private VisionView _visionView;
        private SceneView _sceneView;
        private TextBlock _visionStatus, _visionInfo, _fpsValue;
        private Button _calibrateBtn, _captureModeBtn;
        private TextBlock _cameraValue;
        private Button _testBtn;

        // Key bind capture
        private string _capturing;          // action id waiting for a key, or null
        private Button _captureButton;

        private UpdateInfo _update;
        private DriveMode _lastMode = DriveMode.Off;
        private Button _trainBtn;
        private TextBlock _trainText;

        public MainWindow()
        {
            Title = "2nd|Seat";
            var work = SystemParameters.WorkArea;
            Width = Math.Min(620, work.Width); Height = Math.Min(900, work.Height - 20); MinWidth = 420; MinHeight = 400;
            Background = Ui.Bg; FontFamily = Ui.Font;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            _engine = new Engine(_settings);
            _engine.HandedBack += _ => Dispatcher.BeginInvoke(() => SystemSounds.Exclamation.Play());

            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Border { Padding = new Thickness(28, 24, 28, 28), Child = BuildPage() },
            };

            PreviewKeyDown += OnPreviewKeyDown;
            Loaded += OnLoaded;
            Closed += (_, __) => { _hotkeys?.Dispose(); _engine.Dispose(); };
        }

        // ================================================================== layout

        private UIElement BuildPage()
        {
            var page = new StackPanel();

            var header = new StackPanel { Orientation = Orientation.Horizontal };
            var title = Ui.Title("2nd|Seat");
            title.Margin = new Thickness(0);
            header.Children.Add(title);
            header.Children.Add(new TextBlock
            {
                Text = AppInfo.VersionText, Foreground = Ui.Muted, FontSize = 14,
                VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 0, 6),
            });
            page.Children.Add(header);
            page.Children.Add(Ui.Status(out _gameLabel, out _gameDot, "Waiting for the game..."));

            var checkBtn = Ui.Secondary("Check for updates", async () => await CheckForUpdate(manual: true));
            checkBtn.Padding = new Thickness(12, 4, 12, 4);
            checkBtn.FontSize = 13;
            _updateCheckText = new TextBlock { Foreground = Ui.Muted, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            var updRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            updRow.Children.Add(checkBtn);
            updRow.Children.Add(_updateCheckText);
            page.Children.Add(updRow);

            _banners = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            page.Children.Add(_banners);

            page.Children.Add(BuildDriveCard());
            page.Children.Add(BuildVisionCard());
            page.Children.Add(BuildMapCard());
            page.Children.Add(BuildTuningCard());
            page.Children.Add(BuildLiveCard());
            page.Children.Add(BuildBindsCard());
            page.Children.Add(BuildTestCard());
            return page;
        }

        private UIElement BuildDriveCard()
        {
            _modeText = new TextBlock { Text = "OFF", FontSize = 36, FontWeight = FontWeights.Bold, Foreground = Ui.Text };
            _modeDetail = Ui.Body("Press a button or your key bind to start.");
            _modeDetail.Margin = new Thickness(0, 4, 0, 0);

            _laneBtn = Ui.Primary("Lane assist", () => _engine.Toggle(DriveMode.LaneAssist));
            _fullBtn = Ui.Secondary("Full drive", () => _engine.Toggle(DriveMode.Full));
            var stop = Ui.Secondary("STOP", () => _engine.Stop());
            stop.Background = Ui.Red; stop.BorderBrush = Ui.Red; stop.Foreground = Brushes.White;
            stop.MouseEnter += (_, __) => stop.BorderBrush = Ui.Red;   // keep it red
            stop.MouseLeave += (_, __) => stop.BorderBrush = Ui.Red;

            _recordBtn = Ui.Secondary("● Record drive", ToggleRecording);
            _recordText = new TextBlock { Foreground = Ui.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                Text = "Records pictures + everything 2nd|Seat sees for a drive, into one zip you can send." };
            _trainBtn = Ui.Secondary("Training mode", () => { _engine.ToggleTraining(); RefreshTraining(); });
            _trainText = new TextBlock { Foreground = Ui.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                Text = "Training: you drive, 2nd|Seat rides along, notes where it would have done something different, and remembers exits. Mark a moment with your key bind." };
            var fullSize = new CheckBox { Content = "Sharp pictures (for sign / car training, bigger zip)", IsChecked = _settings.RecordFullSize,
                Foreground = Ui.Muted, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            fullSize.Checked += (_, __) => { _settings.RecordFullSize = true; _settings.Save(); };
            fullSize.Unchecked += (_, __) => { _settings.RecordFullSize = false; _settings.Save(); };
            var recRow = Ui.Row(_recordBtn, _trainBtn, fullSize);
            recRow.Margin = new Thickness(0, 10, 0, 0);
            _modeCard = Ui.Card(Ui.Stack(_modeText, _modeDetail, Ui.Row(_laneBtn, _fullBtn, stop), recRow, _recordText, _trainText));
            _modeCard.BorderThickness = new Thickness(2);
            return _modeCard;
        }

        private UIElement BuildVisionCard()
        {
            _visionStatus = Ui.Body("Vision: starting...", Ui.Text);
            _fpsValue = BigValue();
            _fpsValue.FontSize = 16; _fpsValue.MinWidth = 120;
            var fpsRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            fpsRow.Children.Add(new TextBlock { Text = "Scan rate", Foreground = Ui.Text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
            fpsRow.Children.Add(StepperRow(_fpsValue, () => ChangeFps(-1), () => ChangeFps(+1)));
            fpsRow.Children.Add(new TextBlock { Text = "lower = lighter on slower PCs", Foreground = Ui.Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });

            _calibrateBtn = Ui.Secondary("Show vision your lane", Calibrate);
            _captureModeBtn = Ui.Secondary("", () =>
            {
                _settings.CaptureWholeScreen = !_settings.CaptureWholeScreen;
                _settings.Save();
            });
            var savePic = Ui.Secondary("Save picture", SaveVisionPicture);
            _cameraValue = BigValue(); _cameraValue.FontSize = 14; _cameraValue.MinWidth = 110;
            var camRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            camRow.Children.Add(new TextBlock { Text = "Driving camera", Foreground = Ui.Text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
            camRow.Children.Add(StepperRow(_cameraValue, () => ChangeCamera(-1), () => ChangeCamera(+1)));
            camRow.Children.Add(new TextBlock { Text = "optional: your camera key on keyboard. Camera switches from a controller or wheel are noticed from the picture itself", Foreground = Ui.Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 220 });
            var buttons = Ui.Row(_calibrateBtn, _captureModeBtn, savePic);
            buttons.Margin = new Thickness(0, 10, 0, 0);
            _visionView = new VisionView { Margin = new Thickness(0, 12, 16, 0) };
            _visionInfo = new TextBlock { Foreground = Ui.Muted, FontSize = 13, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), MaxWidth = 260 };
            var viewRow = new StackPanel { Orientation = Orientation.Horizontal };
            viewRow.Children.Add(_visionView);
            viewRow.Children.Add(_visionInfo);

            _sceneView = new SceneView { Margin = new Thickness(0, 6, 0, 0) };
            var stepBack = new TextBlock { Text = "Step-back view (second look, whole road, every 6 pictures):", Foreground = Ui.Muted, FontSize = 12, Margin = new Thickness(0, 14, 0, 0) };

            RefreshFps();
            return Ui.Card(Ui.Stack(
                Heading("What vision sees"),
                Ui.Body("Vision drives the lane. Show it your lane once (any camera view), then check the white line follows your lane's middle."),
                _visionStatus, fpsRow, camRow, buttons, viewRow, stepBack, _sceneView));
        }

        private void ChangeFps(int dir)
        {
            var choices = Settings.FpsChoices;
            int i = Array.IndexOf(choices, _settings.VisionFps);
            if (i < 0) i = Array.IndexOf(choices, 30);
            i = Math.Clamp(i + dir, 0, choices.Length - 1);
            _settings.VisionFps = choices[i];
            _settings.Save();
            RefreshFps();
        }

        private void ChangeCamera(int dir)
        {
            _settings.DrivingCamera = Math.Clamp(_settings.DrivingCamera + dir, 0, 8);
            _settings.Save();
            _cameraValue.Text = _settings.DrivingCamera > 0 ? $"camera {_settings.DrivingCamera}" : "don't check";
        }

        private void RefreshFps() => _fpsValue.Text = $"{_settings.VisionFps} per second";

        private void Calibrate()
        {
            var frame = _engine.Vision.LastFrame;
            if (frame == null)
            {
                MessageBox.Show("Vision hasn't got a picture from the game yet. Start the game (borderless or windowed) and try again.", "2nd|Seat");
                return;
            }
            var win = new CalibrationWindow(frame) { Owner = this };
            if (win.ShowDialog() == true && win.Quad != null)
            {
                _settings.VisionQuad = win.Quad;   // a new array: vision picks it up within a second
                _engine.Vision.TakeViewReference(); // this is the camera view to drive with
                if (_engine.Vision.Camera.Current > 0) _settings.DrivingCamera = _engine.Vision.Camera.Current;
                // The far edge's distance follows from how much narrower the lane looks there.
                if (win.WidthRatio > 1.2) _settings.VisionFar = Math.Clamp(_settings.VisionNear * win.WidthRatio, 12, 80);
                _settings.Save();
            }
        }

        /// <summary>Saves what vision captured as a picture file and shows it in Explorer (for checking / sending).</summary>
        private void SaveVisionPicture()
        {
            var f = _engine.Vision.LastFrame;
            if (f == null) { MessageBox.Show("Vision hasn't got a picture from the game yet.", "2nd|Seat"); return; }
            try
            {
                var bmp = System.Windows.Media.Imaging.BitmapSource.Create(f.Width, f.Height, 96, 96, PixelFormats.Bgr32, null, f.Bgra, f.Stride);
                var path = System.IO.Path.Combine(AppInfo.DataDir, $"vision-{DateTime.Now:yyyyMMdd-HHmmss}.png");
                using (var fs = System.IO.File.Create(path))
                {
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    enc.Save(fs);
                }
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            }
            catch (Exception ex) { MessageBox.Show("Couldn't save the picture: " + ex.Message, "2nd|Seat"); }
        }

        private void RefreshVision()
        {
            var v = _engine.Vision;
            var rep = v.Latest;
            bool calibrated = _settings.VisionQuad != null;
            _visionStatus.Text = $"Vision: {v.CaptureState}" +
                (v.FramesPerSecond > 0 ? $" · {v.FramesPerSecond:0} pictures/s · {v.ProcessMs:0} ms each" : "") +
                (calibrated ? "" : "\nNot set up yet: press \"Show vision your lane\".");
            _calibrateBtn.Content = calibrated ? "Show vision your lane again" : "Show vision your lane";
            _cameraValue.Text = _settings.DrivingCamera > 0 ? $"camera {_settings.DrivingCamera}" : "don't check";
            _captureModeBtn.Content = _settings.CaptureWholeScreen ? "Capturing: whole screen" : "Capturing: game window";

            _visionView.Update(rep?.Lane, rep?.Scene);
            _sceneView.Update(rep?.Scene);
            if (rep == null) { _visionInfo.Text = ""; return; }
            var conf = rep.Confidence;
            _visionInfo.Text =
                $"Sure      {conf:P0}{(conf >= 0.55 ? "" : "  (too low to drive)")}\n" +
                $"Seeing    {rep.Status}\n" +
                (rep.Scene != null ? $"Road      {rep.Scene.Summary}\n" : "") +
                (rep.LaneOffset is float off ? $"Position  {Math.Abs(off):0.0} m {(off > 0.05 ? "left" : off < -0.05 ? "right" : "")} of centre\n" : "") +
                $"\nTeal / orange = white / yellow paint\nGrey = possible lines\nYellow = your lane (dashed = guessed)\nWhite = lane middle\nRed = your truck";
        }

        private UIElement BuildMapCard()
        {
            _mapStatus = Ui.Body("Map: checking...", Ui.Text);
            _mapBuildBtn = Ui.Secondary("Build map", async () =>
            {
                _mapBuildBtn.IsEnabled = false;
                var error = await _engine.BuildMapAsync();
                if (error != null) MessageBox.Show(error, "2nd|Seat", MessageBoxButton.OK, MessageBoxImage.Warning);
                _mapBuildBtn.IsEnabled = true;
            });
            _mapBuildBtn.HorizontalAlignment = HorizontalAlignment.Left;
            _laneView = new LaneView { Margin = new Thickness(0, 12, 0, 8) };
            _mapReadout = new TextBlock { Foreground = Ui.Muted, FontSize = 13, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap };
            _mapNotes = new TextBlock { Foreground = Ui.Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Opacity = 0.7 };
            return Ui.Card(Ui.Stack(
                Heading("Map hints"),
                Ui.Body("Optional helper: built once from your own game files, it warns about curves and junctions ahead and suggests speed. Vision does the actual lane keeping."),
                _mapStatus, _mapBuildBtn, _laneView, _mapReadout, _mapNotes));
        }

        private UIElement BuildTuningCard()
        {
            _speedValue = BigValue();
            _gapValue = BigValue();
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var speed = Ui.Stack(Ui.Body("Set speed (full drive)"),
                StepperRow(_speedValue, () => ChangeSpeed(-1), () => ChangeSpeed(+1)));
            var gap = Ui.Stack(Ui.Body("Following gap"),
                StepperRow(_gapValue, () => ChangeGap(-0.5), () => ChangeGap(+0.5)));
            Grid.SetColumn(gap, 1);
            grid.Children.Add(speed);
            grid.Children.Add(gap);
            RefreshTuning();
            return Ui.Card(grid);
        }

        private static TextBlock BigValue() => new TextBlock
        {
            FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Ui.Text, MinWidth = 90,
            TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        private static StackPanel StepperRow(TextBlock value, Action minus, Action plus)
        {
            var m = Ui.Secondary("−", minus); m.Padding = new Thickness(14, 6, 14, 6);
            var p = Ui.Secondary("+", plus); p.Padding = new Thickness(14, 6, 14, 6);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(m); row.Children.Add(value); row.Children.Add(p);
            return row;
        }

        private UIElement BuildLiveCard()
        {
            _liveText = new TextBlock { Foreground = Ui.Muted, FontSize = 14, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap };
            return Ui.Card(Ui.Stack(Heading("Live"), _liveText));
        }

        private UIElement BuildBindsCard()
        {
            _bindList = new StackPanel();
            var reset = Ui.Secondary("Reset to defaults", () =>
            {
                _settings.Hotkeys = Settings.Defaults();
                _settings.Save();
                ApplyHotkeys();
            });
            reset.Margin = new Thickness(0, 8, 0, 0);
            reset.HorizontalAlignment = HorizontalAlignment.Left;
            return Ui.Card(Ui.Stack(
                Heading("Key binds"),
                Ui.Body("These work while the game is in front. Click a bind, then press the keys you want. Esc cancels, Delete clears. Buttons in this window switch you back to the game by themselves."),
                _bindList, reset));
        }

        private UIElement BuildTestCard()
        {
            _testOutput = new TextBlock { Foreground = Ui.Muted, FontSize = 13, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            _testBtn = Ui.Secondary("Run input test", async () => await RunInputTest());
            _testBtn.HorizontalAlignment = HorizontalAlignment.Left;
            return Ui.Card(Ui.Stack(
                Heading("Input test"),
                Ui.Body("With the truck stopped in game: switches to the game, steers left, right, then centre, and shows what the game applied."),
                _testBtn, _testOutput));
        }

        private static TextBlock Heading(string text)
        {
            var h = Ui.Heading(text);
            h.Margin = new Thickness(0, 0, 0, 8);
            return h;
        }

        // ================================================================== startup

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            _hotkeys = new HotkeyManager(this);
            _hotkeys.Pressed += OnHotkey;
            ApplyHotkeys();

            _engine.Start();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (_, __) => RefreshStatus();
            timer.Start();

            // Slow checks off the UI thread.
            var installNotes = await Task.Run(InstallGamePlugins);
            foreach (var note in installNotes) AddBanner(note, Ui.Muted);

            var warnings = await Task.Run(ResourceCheck.Warnings);
            if (warnings.Count > 0)
                AddBanner("Before you drive:\n• " + string.Join("\n• ", warnings), Ui.Accent);

            await CheckForUpdate(manual: false);

            // Keep checking while the app is open, so a new release shows up without a restart.
            var updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
            updateTimer.Tick += async (_, __) => await CheckForUpdate(manual: false);
            updateTimer.Start();
        }

        private async Task CheckForUpdate(bool manual)
        {
            if (manual) _updateCheckText.Text = "Checking...";
            var info = await Updater.CheckAsync();
            if (info?.IsNewer == true)
            {
                _update = info;
                ShowUpdateBanner();
                _updateCheckText.Text = $"{info.Tag} available (see the top of the window).";
            }
            else if (manual)
            {
                _updateCheckText.Text = info == null ? "Couldn't reach GitHub. Try again in a bit." : $"You're up to date ({AppInfo.VersionText}).";
            }
        }

        private static List<string> InstallGamePlugins()
        {
            var notes = new List<string>();
            foreach (var game in new[] { GameInstaller.Ats, GameInstaller.Ets2 })
            {
                var folder = GameInstaller.FindGameFolder(game);
                if (folder == null) continue;
                switch (GameInstaller.InstallPlugin(folder, game))
                {
                    case PluginInstallResult.Installed: notes.Add($"{game.Name}: game plugin installed."); break;
                    case PluginInstallResult.InstalledRestartGame: notes.Add($"{game.Name}: game plugin updated. Restart the game to load it."); break;
                    case PluginInstallResult.AlreadyUpToDate: break;
                    case PluginInstallResult.NoEmbeddedPlugin: notes.Add("Dev build without the game plugin inside: copy secondseat.dll yourself."); return notes;
                    case var r: notes.Add($"{game.Name}: couldn't install the game plugin ({r}). See 2ndseat.log."); break;
                }
            }
            return notes;
        }

        private void AddBanner(string text, Brush accent)
        {
            var card = Ui.Card(Ui.Body(text, Ui.Text));
            card.BorderBrush = accent;
            _banners.Children.Add(card);
        }

        private void ShowUpdateBanner()
        {
            if (_updateBanner != null) _banners.Children.Remove(_updateBanner);
            var text = Ui.Body($"Update {_update.Tag} is ready.", Ui.Text);
            var btn = Ui.Primary("Update now", async () =>
            {
                _engine.Stop();
                text.Text = $"Downloading {_update.Tag}...";
                if (await Updater.DownloadAndRestartAsync(_update, pct => Dispatcher.BeginInvoke(() => text.Text = $"Downloading {_update.Tag}... {pct}%")))
                    Application.Current.Shutdown();
                else
                    text.Text = "Update failed (see 2ndseat.log). Still on the current version.";
            });
            btn.HorizontalAlignment = HorizontalAlignment.Left;
            _updateBanner = Ui.Card(Ui.Stack(text, btn));
            _updateBanner.BorderBrush = Ui.Accent;
            _banners.Children.Insert(0, _updateBanner);
        }

        // ================================================================== hotkeys

        private void ApplyHotkeys()
        {
            _failedBinds = _hotkeys?.Apply(_settings.Hotkeys) ?? new List<string>();
            RebuildBindList();
        }

        private void OnHotkey(string action)
        {
            switch (action)
            {
                case HotkeyActions.LaneAssist: _engine.Toggle(DriveMode.LaneAssist); break;
                case HotkeyActions.Full: _engine.Toggle(DriveMode.Full); break;
                case HotkeyActions.Stop: _engine.Stop(); break;
                case HotkeyActions.SpeedUp: ChangeSpeed(+1); break;
                case HotkeyActions.SpeedDown: ChangeSpeed(-1); break;
                case HotkeyActions.GapUp: ChangeGap(+0.5); break;
                case HotkeyActions.GapDown: ChangeGap(-0.5); break;
                case HotkeyActions.InputTest: if (_testBtn.IsEnabled) _ = RunInputTest(); break;
                case HotkeyActions.Record: ToggleRecording(); break;
                case HotkeyActions.Train: _engine.ToggleTraining(); RefreshTraining(); break;
                case HotkeyActions.Mark: _engine.Trainer.Mark(); System.Media.SystemSounds.Asterisk.Play(); break;
            }
        }

        private void RebuildBindList()
        {
            _bindList.Children.Clear();
            foreach (var (id, label) in HotkeyActions.All)
            {
                var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var name = new TextBlock { Text = label, Foreground = Ui.Text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
                if (_failedBinds.Contains(id))
                    name.Inlines.Add(new System.Windows.Documents.Run("   (key taken by another program)") { Foreground = Ui.Red });
                grid.Children.Add(name);

                _settings.Hotkeys.TryGetValue(id, out var hk);
                Button bind = null;
                bind = Ui.Secondary(hk?.ToString() ?? "not set", () => StartCapture(id, bind));
                bind.Padding = new Thickness(14, 6, 14, 6);
                bind.MinWidth = 170;
                Grid.SetColumn(bind, 1);
                grid.Children.Add(bind);

                _bindList.Children.Add(grid);
            }
        }

        private void StartCapture(string action, Button button)
        {
            if (_captureButton != null) RebuildBindList();   // cancel an earlier capture
            _hotkeys.Clear();                                 // so pressing an existing bind doesn't fire it
            _capturing = action;
            _captureButton = button;
            button.Content = "Press keys...";
            button.BorderBrush = Ui.Accent;
            Focus();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_capturing == null) return;
            e.Handled = true;

            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
                return;   // wait for the real key

            if (key == Key.Escape) { /* cancel */ }
            else if (key is Key.Delete or Key.Back) _settings.Hotkeys.Remove(_capturing);
            else
            {
                var hk = new Hotkey(key, Keyboard.Modifiers);
                // One key, one job: take it away from any other action.
                foreach (var other in _settings.Hotkeys.Where(kv => kv.Key != _capturing && kv.Value?.Key == hk.Key && kv.Value.Modifiers == hk.Modifiers).Select(kv => kv.Key).ToList())
                    _settings.Hotkeys.Remove(other);
                _settings.Hotkeys[_capturing] = hk;
            }

            _capturing = null;
            _captureButton = null;
            _settings.Save();
            ApplyHotkeys();
        }

        // ================================================================== speed / gap

        private bool UseMph => (_engine.Status.Truck?.Game ?? "ats") == "ats";
        private double SpeedStep => UseMph ? 5 * 0.44704 : 5 / 3.6;   // 5 mph or 5 km/h, in m/s

        private void ChangeSpeed(int dir)
        {
            _settings.SetSpeed = Math.Clamp(_settings.SetSpeed + dir * SpeedStep, 0, 45);
            _settings.Save();
            RefreshTuning();
        }

        private void ChangeGap(double delta)
        {
            _settings.TimeGap = Math.Clamp(_settings.TimeGap + delta, 1.5, 6);
            _settings.Save();
            RefreshTuning();
        }

        private string FormatSpeed(double ms) => UseMph ? $"{ms / 0.44704:0} mph" : $"{ms * 3.6:0} km/h";

        private void RefreshTuning()
        {
            _speedValue.Text = FormatSpeed(_settings.SetSpeed);
            _gapValue.Text = $"{_settings.TimeGap:0.0} s";
        }

        // ================================================================== status

        private void RefreshStatus()
        {
            var s = _engine.Status;

            _gameLabel.Text = s.GameConnected ? $"Game connected ({(s.Truck?.Game == "eut2" ? "ETS2" : "ATS")})" : "Waiting for the game...";
            _gameDot.Fill = s.GameConnected ? Ui.Green : Ui.Muted;

            // Beep when it engages, so you know without looking (hand-backs beep from the engine).
            if (s.Mode != _lastMode && s.Mode != DriveMode.Off) SystemSounds.Asterisk.Play();
            _lastMode = s.Mode;

            switch (s.Mode)
            {
                case DriveMode.LaneAssist:
                    _modeText.Text = "LANE ASSIST"; _modeText.Foreground = Ui.Accent; _modeCard.BorderBrush = Ui.Accent;
                    _modeDetail.Text = "2nd|Seat steers. You handle throttle and brake." + WhyText(s);
                    break;
                case DriveMode.Full:
                    _modeText.Text = "FULL DRIVE"; _modeText.Foreground = Ui.Green; _modeCard.BorderBrush = Ui.Green;
                    _modeDetail.Text = $"Target {FormatSpeed(s.TargetSpeed)}." + WhyText(s);
                    break;
                default:
                    _modeText.Text = s.TestRunning ? "TESTING" : s.Starting ? "STARTING..." : "OFF"; _modeText.Foreground = Ui.Text; _modeCard.BorderBrush = Ui.Line;
                    bool recent = s.LastHandBack != null && DateTime.UtcNow - s.LastHandBackUtc < TimeSpan.FromSeconds(20);
                    _modeDetail.Text = recent ? "Handed back: " + s.LastHandBack : "Press a button or your key bind to start.";
                    _modeDetail.Foreground = recent ? Ui.Red : Ui.Muted;
                    break;
            }
            if (s.Mode != DriveMode.Off) _modeDetail.Foreground = Ui.Muted;

            _laneBtn.Content = s.Mode == DriveMode.LaneAssist ? "Lane assist: ON" : "Lane assist";
            _fullBtn.Content = s.Mode == DriveMode.Full ? "Full drive: ON" : "Full drive";

            var t = s.Truck;
            _liveText.Text = t == null
                ? "No data yet. Start the game and get in a truck."
                : $"Speed      {FormatSpeed(Math.Abs(t.Speed))}\n" +
                  $"Limit      {(t.SpeedLimit > 0 ? FormatSpeed(t.SpeedLimit) : "none")}\n" +
                  $"Steering   input {t.InSteer,6:0.000}   applied {t.EffSteer,6:0.000}\n" +
                  $"Throttle   input {t.InThrottle,6:0.000}   applied {t.EffThrottle,6:0.000}\n" +
                  $"Brake      input {t.InBrake,6:0.000}   applied {t.EffBrake,6:0.000}" +
                  (t.Paused ? "\n(game paused)" : "");

            RefreshTuning();   // units follow the game
            RefreshMap(s);
            RefreshVision();
            RefreshRecording();
            RefreshTraining();
        }

        private void RefreshTraining()
        {
            var tr = _engine.Trainer;
            _trainBtn.Content = tr.On ? "Training: ON" : "Training mode";
            _trainBtn.BorderBrush = tr.On ? Ui.Accent : Ui.Line;
            if (!tr.On) { _trainText.Text = $"Training: you drive, 2nd|Seat rides along, notes where it would have done something different, and remembers exits ({_engine.RememberedExits} remembered). Mark a moment with your key bind."; return; }
            string agree = double.IsNaN(tr.Agreement) ? "warming up" : $"steers like you {tr.Agreement:P0} of the time";
            string last = tr.LastLesson != null && DateTime.UtcNow - tr.LastLessonUtc < TimeSpan.FromSeconds(15) ? $"\nLast lesson: {tr.LastLesson}" : "";
            _trainText.Text = $"Training: 2nd|Seat {agree} · {tr.Lessons} lessons · {_engine.RememberedExits} exits remembered{last}";
        }

        private async void ToggleRecording()
        {
            var rec = _engine.Recorder;
            if (!rec.Recording)
            {
                rec.Start(_settings);
                System.Media.SystemSounds.Asterisk.Play();
                return;
            }
            _recordBtn.IsEnabled = false;
            _recordText.Text = "Saving the recording...";
            var path = await Task.Run(() => rec.Stop());
            _recordBtn.IsEnabled = true;
            if (path == null) return;
            double mb = System.IO.File.Exists(path) ? new System.IO.FileInfo(path).Length / 1048576.0 : 0;
            _recordText.Text = $"Saved: {System.IO.Path.GetFileName(path)} ({mb:0.0} MB). Send this file.";
            try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
        }

        private void RefreshRecording()
        {
            var rec = _engine.Recorder;
            if (rec.Recording)
            {
                var t = DateTime.UtcNow - rec.StartedUtc;
                _recordBtn.Content = "■ Stop & save";
                _recordBtn.BorderBrush = Ui.Red;
                _recordText.Text = $"Recording {t:m\\:ss} · {rec.Pictures} pictures (stops by itself after {Recorder.MaxLength.TotalMinutes:0} min)";
            }
            else
            {
                _recordBtn.Content = "● Record drive";
                _recordBtn.BorderBrush = Ui.Line;
            }
        }

        private void RefreshMap(EngineStatus s)
        {
            _mapStatus.Text = "Map: " + s.MapState + (s.MapStale ? "  (the game was updated: build again)" : "");
            _mapBuildBtn.Content = s.MapState.StartsWith("ready") ? "Build again" : "Build map";
            _mapBuildBtn.IsEnabled = !s.MapBuilding;
            _mapNotes.Text = string.IsNullOrEmpty(s.MapNotes) ? "" : "Build notes: " + s.MapNotes;

            var t = s.Truck;
            var roads = t != null && _engine.Map.Loaded ? _engine.Map.Nearby(t.X, t.Z, 200) : null;
            _laneView.Update(t, s.Horizon, roads);

            var h = s.Horizon;
            var r = h?.Readout;
            if (t == null || h == null) { _mapReadout.Text = ""; return; }
            if (r == null || !r.OnRoad) { _mapReadout.Text = h.Notes is { Count: > 0 } ? h.Notes[0] : ""; return; }
            var side = r.Offset > 0.05 ? "left" : r.Offset < -0.05 ? "right" : "";
            _mapReadout.Text =
                $"Lane       {r.Lane} of {r.LaneCount} (counted from the middle)\n" +
                $"Position   {Math.Abs(r.Offset):0.0} m {side} of lane centre\n" +
                $"Road type  {r.LookName}{(r.LookFromGame ? "" : " (guessed)")}, lanes {r.LaneWidth:0.0} m\n" +
                $"Ahead      {r.PathLength:0} m of lane" +
                (r.JunctionIn is double j ? $", junction in {j:0} m" : "") +
                (r.JunctionsCrossed > 0 ? $", {r.JunctionsCrossed} junction(s) crossed" : "") + "\n" +
                $"Curves     comfortable at {FormatSpeed(h.ComfortSpeed)}" +
                (h.Notes is { Count: > 0 } ? "\n" + string.Join(" · ", h.Notes) : "");
        }

        private static string WhyText(EngineStatus s) =>
            s.Why is { Count: > 0 } ? "\n" + string.Join(" · ", s.Why) : "";

        private async Task RunInputTest()
        {
            _testBtn.IsEnabled = false;
            _testOutput.Text = "Running...";
            var lines = await _engine.InputTestAsync();
            _testOutput.Text = string.Join("\n", lines);
            _testBtn.IsEnabled = true;
        }
    }
}

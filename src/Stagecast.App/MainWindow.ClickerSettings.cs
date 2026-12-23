using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Stagecast.Core.Configuration;
using Stagecast.Core.Input;
using Path = System.Windows.Shapes.Path;

namespace Stagecast.App;

// The settings window of the clicker: a guide that asks for the four buttons one by one and records what the clicker sends.
public partial class MainWindow
{
    private const int ClickerIntro = -1, ClickerDone = 4;

    private static readonly (ClickerCommand Command, string Name, string Short)[] ClickerSteps =
    [
        (ClickerCommand.Next, "MAJU", "Maju"),
        (ClickerCommand.Previous, "MUNDUR", "Mundur"),
        (ClickerCommand.Blackout, "LAYAR HITAM", "Layar hitam"),
        (ClickerCommand.Restart, "SLIDE PERTAMA", "Slide pertama"),
    ];

    private ClickerKeyMap _clickerKeys = ClickerKeyMap.Default;
    private ClickerConfig _clickerConfig = new();

    private int _clickerStep = ClickerIntro;
    private bool _clickerRecorded;           // the current step has its key and is showing the tick
    private bool _clickerSilent;             // nothing was pressed for a while
    private string _clickerNote = "";
    private readonly int?[] _clickerChosen = new int?[4];
    private readonly ClickerConfig?[] _clickerBefore = new ClickerConfig?[4]; // for going back a step
    private DispatcherTimer? _clickerAdvance, _clickerSilence;
    private ClickerArt? _clickerArt;

    /// <summary>True while the guide takes the keys itself (asking for a button, or trying them out).</summary>
    internal bool ClickerRecording => OpenModalName == "clicker" && _clickerStep > ClickerIntro;

    private void LoadClickerKeys(ClickerConfig config)
    {
        _clickerConfig = config;
        _clickerKeys = new ClickerKeyMap(config.Next, config.Previous, config.Blackout, config.Restart);
    }

    private void OnOpenClickerSettings(object sender, RoutedEventArgs e)
    {
        OpenModal("clicker");
        ShowClickerStep(ClickerIntro);
    }

    internal void CancelClickerRecording()
    {
        _clickerAdvance?.Stop();
        _clickerSilence?.Stop();
        _clickerArt?.Stop();
        _clickerStep = ClickerIntro;
    }

    private void ShowClickerStep(int step)
    {
        _clickerAdvance?.Stop();
        _clickerSilence?.Stop();
        _clickerStep = step;
        _clickerRecorded = false;
        _clickerSilent = false;
        _clickerNote = "";
        if (step == ClickerIntro) Array.Clear(_clickerChosen);
        if (step is >= 0 and < ClickerDone)
        {
            _clickerSilence = StartClickerTimer(10, () =>
            {
                _clickerSilent = true;
                RenderClickerGuide();
            });
        }
        RenderClickerGuide();
    }

    private static DispatcherTimer StartClickerTimer(double seconds, Action then)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { timer.Stop(); then(); };
        timer.Start();
        return timer;
    }

    // Returns true when the key belongs to the guide: nothing turns a slide while this window is open.
    private bool TryRecordClickerKey(KeyEventArgs e)
    {
        if (OpenModalName != "clicker") return false;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) return false; // closes the window
        int virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (_clickerStep == ClickerIntro)
        {
            if (key is Key.Space or Key.Enter && Keyboard.FocusedElement is ButtonBase) return false;
            return _clickerKeys.Map(virtualKey) != ClickerCommand.None;
        }
        if (e.IsRepeat || _clickerRecorded) return true;
        if (Keyboard.Modifiers != ModifierKeys.None || !ClickerKeyMap.IsAssignable(virtualKey))
        {
            _clickerNote = "Tombol dengan Ctrl, Alt, Shift atau Windows belum didukung.";
            RenderClickerGuide();
            return true;
        }
        if (_clickerStep == ClickerDone)
        {
            var command = _clickerKeys.Map(virtualKey);
            string meaning = ClickerSteps.FirstOrDefault(s => s.Command == command).Short ?? "belum dipakai";
            _clickerNote = $"{ClickerKeyMap.KeyName(virtualKey)} → {meaning}";
            RenderClickerGuide();
            return true;
        }

        int step = _clickerStep;
        int earlier = Array.IndexOf(_clickerChosen, virtualKey);
        if (earlier >= 0 && earlier < step)
        {
            _clickerNote = $"{ClickerKeyMap.KeyName(virtualKey)} sudah jadi tombol {ClickerSteps[earlier].Name}. Tekan tombol {ClickerSteps[step].Name} yang lain.";
            _clickerSilent = false;
            RenderClickerGuide();
            return true;
        }

        _clickerSilence?.Stop();
        _clickerBefore[step] = _clickerConfig;
        _clickerChosen[step] = virtualKey;
        ApplyClickerKeys(_clickerKeys.With(ClickerSteps[step].Command, virtualKey));
        _clickerRecorded = true;
        _clickerSilent = false;
        _clickerNote = "";
        _clickerAdvance = StartClickerTimer(1.2, () => ShowClickerStep(step + 1));
        RenderClickerGuide();
        return true;
    }

    private void ApplyClickerKeys(ClickerKeyMap map)
    {
        _clickerKeys = map;
        _clickerConfig = new ClickerConfig
        {
            Next = [.. map.KeysFor(ClickerCommand.Next)],
            Previous = [.. map.KeysFor(ClickerCommand.Previous)],
            Blackout = [.. map.KeysFor(ClickerCommand.Blackout)],
            Restart = [.. map.KeysFor(ClickerCommand.Restart)],
        };
        Persist();
    }

    // Takes back what a step recorded and asks for it again.
    private void RedoClickerStep(int step)
    {
        for (int i = ClickerSteps.Length - 1; i >= step; i--)
        {
            if (_clickerBefore[i] is { } before && _clickerChosen[i] is not null)
            {
                LoadClickerKeys(before);
                Persist();
            }
            _clickerChosen[i] = null;
            _clickerBefore[i] = null;
        }
        ShowClickerStep(step);
    }

    private void StartClickerGuide()
    {
        Array.Clear(_clickerChosen);
        Array.Clear(_clickerBefore);
        ShowClickerStep(0);
    }

    private void RenderClickerGuide()
    {
        int step = _clickerStep;
        bool asking = step is >= 0 and < ClickerDone;
        _clickerArt ??= new ClickerArt(this);

        // The drawing stays in place between screens, so it can move smoothly from button to button.
        if (ClickerPanelBody.Children.Count != 4)
        {
            ClickerPanelBody.Children.Clear();
            ClickerPanelBody.Children.Add(new StackPanel());
            ClickerPanelBody.Children.Add(_clickerArt.View);
            ClickerPanelBody.Children.Add(new StackPanel { MinHeight = 90 });
            ClickerPanelBody.Children.Add(new DockPanel { MinHeight = 44, LastChildFill = false, Margin = new Thickness(0, 8, 0, 0) });
        }
        var header = (StackPanel)ClickerPanelBody.Children[0];
        var body = (StackPanel)ClickerPanelBody.Children[2];
        var footer = (DockPanel)ClickerPanelBody.Children[3];
        header.Children.Clear();
        body.Children.Clear();
        footer.Children.Clear();

        TextBlock Text(string text, double size, string brush, bool semi = false) => new()
        {
            Text = text,
            FontSize = size,
            Foreground = (Brush)FindResource(brush),
            FontFamily = (FontFamily)FindResource(semi ? "FontSemi" : "FontBody"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6),
        };
        Button MakeButton(string label, Action click, Dock dock, string style = "ToolButton")
        {
            var button = new Button { Content = label, Style = (Style)FindResource(style), Margin = new Thickness(0) };
            button.Click += (_, _) => click();
            DockPanel.SetDock(button, dock);
            footer.Children.Add(button);
            return button;
        }

        if (asking)
        {
            header.Children.Add(new TextBlock { Text = $"Langkah {step + 1} dari 4", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 0, 0, 6) });
            var bars = new UniformGrid { Rows = 1 };
            for (int i = 0; i < ClickerSteps.Length; i++)
            {
                string brush = i < step || (i == step && _clickerRecorded) ? "Ok" : i == step ? "Warn" : "Line";
                bars.Children.Add(new Border { Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 6, 0), Background = (Brush)FindResource(brush) });
            }
            header.Children.Add(bars);
        }
        _clickerArt.View.Visibility = step == ClickerDone ? Visibility.Collapsed : Visibility.Visible;

        if (step == ClickerIntro)
        {
            _clickerArt.Show(-1, false);
            body.Children.Add(Text("Atur clicker Anda", 24, "Text", true));
            body.Children.Add(Text("Tekan 4 tombol satu per satu. Butuh sekitar setengah menit.", 14, "Muted"));
            bool standard = _clickerConfig is { Next: null, Previous: null, Blackout: null, Restart: null };
            body.Children.Add(Text(standard ? "Sekarang memakai tombol standar" : "Sekarang memakai tombol yang sudah diatur", 13, "Ok"));
            MakeButton("Kembalikan ke standar", () =>
            {
                LoadClickerKeys(new ClickerConfig());
                Persist();
                ShowClickerStep(ClickerIntro);
            }, Dock.Left);
            MakeButton("Mulai atur", StartClickerGuide, Dock.Right, "ActionButton");
        }
        else if (asking)
        {
            _clickerArt.Show(step, _clickerRecorded);
            string name = ClickerSteps[step].Name;
            if (_clickerRecorded)
            {
                body.Children.Add(Text("Tercatat", 24, "Ok", true));
                body.Children.Add(Text($"Tombol {name} = {ClickerKeyMap.KeyName(_clickerChosen[step]!.Value)}", 14, "Ok"));
                MakeButton("Ulangi tombol ini", () => RedoClickerStep(step), Dock.Left);
            }
            else
            {
                body.Children.Add(Text($"Tekan tombol {name}", 24, "Text", true));
                body.Children.Add(Text("di clicker Anda", 14, "Muted"));
                if (_clickerNote.Length > 0) body.Children.Add(Text(_clickerNote, 14, "Warn"));
                else if (_clickerSilent) body.Children.Add(Text("Belum ada tombol terbaca. Cek baterai dan dongle USB, klik jendela Stagecast sekali, atau lewati. Tombol laser dan sebagian tombol volume tidak mengirim apa pun.", 13, "Warn"));
                if (step > 0) MakeButton("Kembali", () => RedoClickerStep(step - 1), Dock.Left);
                MakeButton("Lewati", () => ShowClickerStep(step + 1), Dock.Right);
            }
        }
        else
        {
            _clickerArt.Stop();
            body.Children.Add(Text("Clicker siap", 24, "Text", true));
            for (int i = 0; i < ClickerSteps.Length; i++)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 0) };
                var value = Text(_clickerChosen[i] is { } key ? ClickerKeyMap.KeyName(key) : "standar (dilewati)", 14, _clickerChosen[i] is null ? "Muted" : "Text");
                DockPanel.SetDock(value, Dock.Right);
                row.Children.Add(value);
                var label = Text(ClickerSteps[i].Short, 14, "Text");
                label.TextAlignment = TextAlignment.Left;
                row.Children.Add(label);
                body.Children.Add(new Border { BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 7, 0, 1), Child = row });
            }
            var trial = new StackPanel();
            trial.Children.Add(Text("Coba tekan tombol clicker", 13, "Muted"));
            trial.Children.Add(Text(_clickerNote.Length > 0 ? _clickerNote : "Menunggu…", 20, "Ok", true));
            body.Children.Add(new Border { BorderBrush = (Brush)FindResource("Ok"), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Margin = new Thickness(0, 10, 0, 0), Child = trial });
            MakeButton("Ulangi dari awal", StartClickerGuide, Dock.Left);
            MakeButton("Selesai", CloseModal, Dock.Right, "ActionButton");
        }

        ClickerArt.FadeIn(body);
        // Keep the keyboard in this window: a removed button or a web page must not swallow the clicker.
        ClickerPanelBody.Focusable = true;
        ClickerPanelBody.FocusVisualStyle = null;
        Keyboard.Focus(ClickerPanelBody);
    }

    // The drawing of a clicker with a finger that presses the button being asked for.
    private sealed class ClickerArt
    {
        private static readonly (double X, double Y, double Radius)[] Spots = [(130, 112, 46), (130, 185, 36), (109, 243, 30), (151, 243, 30)];

        private readonly Brush _idle, _asked, _done;
        private readonly Canvas _canvas = new() { Width = 260, Height = 300 };
        private readonly Path[] _buttons = new Path[4];
        private readonly ScaleTransform[] _scales = new ScaleTransform[4];
        private readonly Ellipse _glow;
        private readonly Canvas _waves = new() { Opacity = 0 };
        private readonly Path _finger;
        private readonly TranslateTransform _fingerAt = new(250, 320), _fingerPress = new(), _glowAt = new(130, 112);
        private readonly Grid _tick;
        private readonly ScaleTransform _tickScale = new(0.5, 0.5);
        private int _looping = -1;

        public ClickerArt(FrameworkElement resources)
        {
            Brush Res(string key) => (Brush)resources.FindResource(key);
            (_idle, _asked, _done) = (Res("LineStrong"), Res("Warn"), Res("Ok"));
            var dark = Res("Bg");

            Path Shape(string data, Brush fill, Brush? stroke = null, double thickness = 0) => new()
            {
                Data = Geometry.Parse(data),
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = thickness,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };

            foreach (var data in new[] { "M95,22 Q130,-2 165,22", "M78,12 Q130,-24 182,12" }) _waves.Children.Add(Shape(data, Brushes.Transparent, _asked, 3));
            _canvas.Children.Add(_waves);

            var body = new System.Windows.Shapes.Rectangle { Width = 120, Height = 258, RadiusX = 52, RadiusY = 52, Fill = Res("Raised"), Stroke = _idle, StrokeThickness = 3 };
            Canvas.SetLeft(body, 70);
            Canvas.SetTop(body, 36);
            _canvas.Children.Add(body);

            _glow = new Ellipse { Fill = _asked, Opacity = 0, RenderTransform = _glowAt, Width = 92, Height = 92, Margin = new Thickness(-46, -46, 0, 0) };
            _canvas.Children.Add(_glow);

            string[] outlines =
            [
                "M96,112 A34,34 0 1 1 164,112 A34,34 0 1 1 96,112 Z",
                "M106,185 A24,24 0 1 1 154,185 A24,24 0 1 1 106,185 Z",
                "M100,226 H118 A8,8 0 0 1 126,234 V252 A8,8 0 0 1 118,260 H100 A8,8 0 0 1 92,252 V234 A8,8 0 0 1 100,226 Z",
                "M142,226 H160 A8,8 0 0 1 168,234 V252 A8,8 0 0 1 160,260 H142 A8,8 0 0 1 134,252 V234 A8,8 0 0 1 142,226 Z",
            ];
            string[] symbols = ["M122,98 L144,112 L122,126 Z", "M138,175 L122,185 L138,195 Z", "M101,235 H117 V251 H101 Z", "M144,235 H147 V251 H144 Z M148,243 L159,235 V251 Z"];
            for (int i = 0; i < 4; i++)
            {
                _scales[i] = new ScaleTransform(1, 1, Spots[i].X, Spots[i].Y);
                _buttons[i] = Shape(outlines[i], _idle);
                _buttons[i].RenderTransform = _scales[i];
                var symbol = Shape(symbols[i], dark);
                symbol.RenderTransform = _scales[i];
                _canvas.Children.Add(_buttons[i]);
                _canvas.Children.Add(symbol);
            }

            _finger = Shape("M0,0 C-8,-8 4,-18 14,-10 L52,28 C74,36 92,62 84,90 L60,112 C36,106 30,80 22,62 C10,52 6,44 14,40 C20,38 26,42 30,46 Z", Res("Text"), dark, 3);
            _finger.RenderTransform = new TransformGroup { Children = { _fingerPress, _fingerAt } };
            _finger.Opacity = 0;
            _canvas.Children.Add(_finger);

            _tick = new Grid { Width = 60, Height = 60, Opacity = 0, RenderTransform = _tickScale, RenderTransformOrigin = new Point(0.5, 0.5) };
            _tick.Children.Add(new Ellipse { Fill = _done });
            _tick.Children.Add(Shape("M16,30 L26,40 L46,20", Brushes.Transparent, dark, 7));
            Canvas.SetLeft(_tick, 182);
            Canvas.SetTop(_tick, 40);
            _canvas.Children.Add(_tick);

            View = new Viewbox { Height = 210, Margin = new Thickness(0, 10, 0, 10), Child = _canvas };
        }

        public Viewbox View { get; }

        private static bool Animate => SystemParameters.ClientAreaAnimation;

        private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        private static void To(IAnimatable target, DependencyProperty property, double value, double seconds)
        {
            var animation = new DoubleAnimation(value, TimeSpan.FromSeconds(Animate ? seconds : 0)) { EasingFunction = Ease };
            target.BeginAnimation(property, animation);
        }

        private static DoubleAnimationUsingKeyFrames Loop(params (double At, double Value)[] frames)
        {
            var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            foreach (var (at, value) in frames) animation.KeyFrames.Add(new EasingDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(at)), Ease));
            return animation;
        }

        public static void FadeIn(UIElement element)
        {
            var move = new TranslateTransform();
            element.RenderTransform = move;
            To(move, TranslateTransform.YProperty, 0, 0);
            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(Animate ? 0.45 : 0)) { EasingFunction = Ease });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromSeconds(Animate ? 0.45 : 0)) { EasingFunction = Ease });
        }

        /// <summary>Points at a button (-1: none), or shows the tick once it was recorded.</summary>
        public void Show(int step, bool recorded)
        {
            for (int i = 0; i < 4; i++) _buttons[i].Fill = step >= 0 && (i < step || (i == step && recorded)) ? _done : i == step ? _asked : _idle;
            To(_tick, UIElement.OpacityProperty, recorded ? 1 : 0, 0.4);
            To(_tickScale, ScaleTransform.ScaleXProperty, recorded ? 1 : 0.5, 0.5);
            To(_tickScale, ScaleTransform.ScaleYProperty, recorded ? 1 : 0.5, 0.5);
            if (step < 0 || recorded)
            {
                Stop();
                return;
            }

            var spot = Spots[step];
            _glow.Width = _glow.Height = spot.Radius * 2;
            _glow.Margin = new Thickness(-spot.Radius, -spot.Radius, 0, 0);
            To(_glowAt, TranslateTransform.XProperty, spot.X, 0.7);
            To(_glowAt, TranslateTransform.YProperty, spot.Y, 0.7);
            To(_fingerAt, TranslateTransform.XProperty, spot.X + 4, 0.7);
            To(_fingerAt, TranslateTransform.YProperty, spot.Y + 4, 0.7);
            To(_finger, UIElement.OpacityProperty, 1, 0.4);
            if (_looping == step) return;
            Stop(keepFinger: true);
            _looping = step;
            if (!Animate)
            {
                _glow.Opacity = 0.35;
                return;
            }

            // One press every two seconds: come closer, press, let go, step back.
            var approach = Loop((0, 30), (0.8, 0), (1.3, 0), (2.1, 30));
            _fingerPress.BeginAnimation(TranslateTransform.XProperty, approach);
            _fingerPress.BeginAnimation(TranslateTransform.YProperty, approach);
            var press = Loop((0, 1), (0.7, 1), (0.9, 0.88), (1.2, 0.88), (1.5, 1), (2.1, 1));
            _scales[step].BeginAnimation(ScaleTransform.ScaleXProperty, press);
            _scales[step].BeginAnimation(ScaleTransform.ScaleYProperty, press);
            _glow.BeginAnimation(UIElement.OpacityProperty, Loop((0, 0.12), (1.05, 0.5), (2.1, 0.12)));
            _waves.BeginAnimation(UIElement.OpacityProperty, Loop((0, 0), (0.75, 0), (1.05, 1), (1.7, 0), (2.1, 0)));
        }

        public void Stop(bool keepFinger = false)
        {
            _looping = -1;
            _fingerPress.BeginAnimation(TranslateTransform.XProperty, null);
            _fingerPress.BeginAnimation(TranslateTransform.YProperty, null);
            foreach (var scale in _scales)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
            _glow.BeginAnimation(UIElement.OpacityProperty, null);
            _waves.BeginAnimation(UIElement.OpacityProperty, null);
            _glow.Opacity = 0;
            if (!keepFinger) To(_finger, UIElement.OpacityProperty, 0, 0.4);
        }
    }
}

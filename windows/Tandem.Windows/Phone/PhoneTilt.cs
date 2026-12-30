using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace Tandem;

/// <summary>
/// Efekt 3D telefonu: pochyla się w stronę myszy, w prawdziwej perspektywie, z widocznym bokiem obudowy.
///
/// W spoczynku widać zwykły, ostry element. Dopiero w ruchu zasłania go scena 3D, na której ten sam element jest teksturą;
/// on sam zostaje pod spodem niewidoczny i dalej przyjmuje kliknięcia. Pętla rysowania działa tylko, dopóki coś się rusza.
/// </summary>
internal sealed class PhoneTilt
{
    private const double MaxYaw = 11, MaxPitch = 7, Depth = 21, Camera = 780;
    private const int Layers = 12;

    private readonly FrameworkElement _host;
    private readonly Viewport3D _view = new() { IsHitTestVisible = false, Visibility = Visibility.Hidden, ClipToBounds = false };
    private readonly AxisAngleRotation3D _yaw = new(new Vector3D(0, 1, 0), 0), _pitch = new(new Vector3D(1, 0, 0), 0);
    private readonly TranslateTransform3D _move = new();
    private Spring _x = new(150, 19), _y = new(150, 19), _lift = new(120, 11), _press = new(420, 34);
    private TimeSpan _last;
    private bool _running, _enabled = true, _still;

    /// <summary>Położenie po każdym kroku: pochylenie w bok i w górę (−1…1) oraz uniesienie w pikselach.</summary>
    public event Action<double, double, double>? Moved;
    /// <summary>Scena 3D właśnie zastąpiła zwykły telefon (true) albo odwrotnie.</summary>
    public event Action<bool>? Switched;

    public UIElement View => _view;
    public bool IsMoving => _running;

    /// <param name="host">Element, który znika na czas ruchu.</param>
    /// <param name="face">Jego zawartość – tekstura przodu.</param>
    /// <param name="body">Sama obudowa (z tyłu za przodem), malowana na warstwach grubości.</param>
    public PhoneTilt(FrameworkElement host, FrameworkElement face, FrameworkElement body, Size size, Size view)
    {
        _host = host;
        (_view.Width, _view.Height) = (view.Width, view.Height);
        _view.Camera = new PerspectiveCamera(new Point3D(0, 0, Camera), new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), 2 * Math.Atan(view.Width / 2 / Camera) * 180 / Math.PI);
        RenderOptions.SetBitmapScalingMode(_view, BitmapScalingMode.HighQuality);

        var edge = Snapshot(body, size);
        var models = new Model3DGroup();
        models.Children.Add(new AmbientLight(Colors.White));
        // Od tyłu do przodu: przezroczyste rogi muszą trafić na to, co już narysowane.
        for (int i = Layers; i >= 1; i--)
        {
            double z = -Depth * i / Layers;
            byte shade = (byte)(i == 1 ? 235 : 118 + 60 * Math.Sin(Math.PI * i / Layers)); // metalowy bok: jaśniejszy środek, ciemniejsze krawędzie
            models.Children.Add(Quad(size, z, LockPaint.Freeze(new DiffuseMaterial(new ImageBrush(edge)) { AmbientColor = Color.FromRgb(shade, shade, shade) })));
        }
        var live = new BitmapCacheBrush { Target = face, BitmapCache = new BitmapCache(2) { EnableClearType = false, SnapsToDevicePixels = false } };
        models.Children.Add(Quad(size, 0, new DiffuseMaterial(live)));
        var center = new Point3D(0, 0, -Depth / 2);
        models.Transform = new Transform3DGroup { Children = { new RotateTransform3D(_yaw, center), new RotateTransform3D(_pitch, center), _move } };
        _view.Children.Add(new ModelVisual3D { Content = models });
        host.Unloaded += (_, _) => Stop();
    }

    /// <summary>Wyłączone w Ustawieniach, „mniej animacji” w Windowsie albo komputer bez grafiki 3D.</summary>
    public bool Enabled
    {
        get => _enabled && SystemParameters.ClientAreaAnimation && RenderCapability.Tier >> 16 >= 2;
        set
        {
            _enabled = value;
            if (!value) Rest();
        }
    }

    /// <summary>Tapety, układanie i klonowanie: telefon stoi prosto i nie ucieka spod kursora.</summary>
    public bool Still
    {
        get => _still;
        set
        {
            _still = value;
            if (value) Rest();
        }
    }

    /// <summary>Kursor nad telefonem: −1…1 od środka.</summary>
    public void Aim(double x, double y)
    {
        if (!Enabled || _still) return;
        (_x.Target, _y.Target) = (Math.Clamp(x, -1, 1), Math.Clamp(y, -1, 1));
        Start();
    }

    public void Rest()
    {
        (_x.Target, _y.Target, _press.Target) = (0, 0, 0);
        if (_view.Visibility == Visibility.Visible) Start();
    }

    /// <summary>Wciśnięcie palcem: telefon cofa się odrobinę w głąb.</summary>
    public void Press(bool down)
    {
        if (!Enabled && down) return;
        _press.Target = down ? 1 : 0;
        if (Enabled) Start();
    }

    /// <summary>iPhone się połączył: telefon podskakuje i opada.</summary>
    public void Bounce()
    {
        if (!Enabled || _still || !_host.IsVisible) return;
        _lift.Speed = 210;
        _y.Speed += 5;
        Start();
    }

    private void Start()
    {
        if (_running || !_host.IsVisible) return;
        _running = true;
        _last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    private void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _last) return; // WPF potrafi zawołać dwa razy na jedną klatkę
        double dt = _last == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - _last).TotalSeconds, 0.05);
        _last = now;
        bool moving = _x.Step(dt) | _y.Step(dt) | _lift.Step(dt) | _press.Step(dt);
        Show();
        if (moving) return;
        Stop();
    }

    private void Show()
    {
        bool flat = _x.IsZero && _y.IsZero && _lift.IsZero && _press.IsZero;
        _yaw.Angle = _x.Value * MaxYaw;
        _pitch.Angle = -_y.Value * MaxPitch;
        _move.OffsetY = _lift.Value;
        _move.OffsetZ = -_press.Value * 26;
        if (flat != (_view.Visibility == Visibility.Hidden)) Switched?.Invoke(!flat);
        _view.Visibility = flat ? Visibility.Hidden : Visibility.Visible;
        _host.Opacity = flat ? 1 : 0;
        Moved?.Invoke(_x.Value, _y.Value, _lift.Value);
    }

    /// <summary>Tylko testy: ustawia pochylenie od razu.</summary>
    internal void Pose(double x, double y)
    {
        (_x.Value, _x.Target, _x.Speed) = (x, x, 0);
        (_y.Value, _y.Target, _y.Speed) = (y, y, 0);
        Show();
    }

    private static BitmapSource Snapshot(FrameworkElement body, Size size)
    {
        body.Measure(size);
        body.Arrange(new Rect(size));
        var bitmap = new RenderTargetBitmap((int)(size.Width * 2), (int)(size.Height * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(body);
        bitmap.Freeze();
        return bitmap;
    }

    private static GeometryModel3D Quad(Size size, double z, Material material)
    {
        double x = size.Width / 2, y = size.Height / 2;
        var mesh = new MeshGeometry3D
        {
            Positions = [new(-x, y, z), new(x, y, z), new(x, -y, z), new(-x, -y, z)],
            TextureCoordinates = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            TriangleIndices = [0, 2, 1, 0, 3, 2],
        };
        mesh.Freeze();
        return new GeometryModel3D(mesh, material);
    }

    /// <summary>Sprężyna z tłumieniem: płynna także wtedy, gdy cel zmienia się w trakcie ruchu.</summary>
    private struct Spring(double stiffness, double damping)
    {
        public double Value, Speed, Target;

        public readonly bool IsZero => Target == 0 && Value == 0;

        public bool Step(double dt)
        {
            // Małe kroki – przy zgubionych klatkach sprężyna nie może się rozbujać.
            int steps = Math.Max(1, (int)Math.Ceiling(dt / 0.008));
            for (int i = 0; i < steps; i++)
            {
                Speed += (stiffness * (Target - Value) - damping * Speed) * dt / steps;
                Value += Speed * dt / steps;
            }
            double scale = Math.Max(1, Math.Abs(Target));
            if (Math.Abs(Target - Value) > 0.002 * scale || Math.Abs(Speed) > 0.02 * scale) return true;
            (Value, Speed) = (Target, 0);
            return false;
        }
    }
}

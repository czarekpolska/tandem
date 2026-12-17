using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Tandem;

public partial class PairWindow : Window
{
    public PairWindow(Config config)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Tandem.Theme.TandemTheme.ApplyFrame(this);

        var ips = NetworkInfo.LocalIPv4Addresses();
        string url = BuildPairUrl(ips, config);

        QrImage.Source = RenderQr(url);
        AddressText.Text = ips.Count == 0
            ? "Brak połączenia z siecią — podłącz komputer do Wi-Fi lub kabla."
            : $"Adres komputera: {string.Join(", ", ips)} (port {config.Port})";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// tandem://pair?name=...&amp;ips=a,b&amp;port=...&amp;token=...&amp;fp=... (fp = odcisk certyfikatu TLS komputera)
    /// Ten sam link zadziała też po zeskanowaniu zwykłym aparatem iPhone'a.
    /// </summary>
    private static string BuildPairUrl(List<string> ips, Config config) =>
        "tandem://pair" +
        $"?name={Uri.EscapeDataString(Environment.MachineName)}" +
        $"&ips={Uri.EscapeDataString(string.Join(",", ips))}" +
        $"&port={config.Port}" +
        $"&token={Uri.EscapeDataString(config.Token)}" +
        $"&fp={TlsIdentity.Fingerprint}";

    private static BitmapImage RenderQr(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(10);

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        return image;
    }
}

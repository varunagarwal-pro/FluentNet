using System.Buffers.Binary;
using System.IO.Compression;
using System.Xml.Linq;
using FluentNet.Core.Models;
using FluentNet.Core.Services;
using Xunit;

namespace FluentNet.Tests;

public sealed class UiAndEngineRegressionTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void MainWindowXaml_ScrollViewers_ReserveRightSpace_And_KeepHeaderActionsFixed()
    {
        string xamlPath = Path.Combine(RepoRoot, "src", "FluentNet.App", "MainWindow.xaml");
        XDocument doc = XDocument.Load(xamlPath);
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        List<XElement> scrollViewers = doc.Descendants(ns + "ScrollViewer").ToList();
        Assert.NotEmpty(scrollViewers);

        string[] headerActions = { "FlushDns_Click", "RecommendedSettings_Click", "ResetDefaults_Click", "RescanButton_Click" };
        foreach (XElement sv in scrollViewers)
        {
            XElement? content = sv.Elements().FirstOrDefault();
            Assert.NotNull(content);

            string? margin = content!.Attribute("Margin")?.Value ?? content.Attribute("Padding")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(margin), $"ScrollViewer '{sv.Attribute("Name")?.Value}' child must reserve right margin/padding >= 18px for scrollbar clearance.");

            string[] parts = margin!.Split(',');
            Assert.True(parts.Length == 4 && double.TryParse(parts[2], out double right) && right >= 18,
                $"ScrollViewer '{sv.Attribute("Name")?.Value}' right margin/padding '{margin}' must be >= 18px so scrollbar never overlaps UI controls.");

            Assert.DoesNotContain(sv.Descendants(ns + "Button"), b => headerActions.Contains(b.Attribute("Click")?.Value));
        }
    }

    [Fact]
    public void WinUiXaml_NeverUsesCornerRadius999Ovals()
    {
        string appDir = Path.Combine(RepoRoot, "src", "FluentNet.App");
        foreach (string xamlFile in Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories))
        {
            string content = File.ReadAllText(xamlFile);
            Assert.DoesNotContain("CornerRadius=\"999\"", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ApplyEngine_UsesNlMtu_NotNlMtuBytes_And_ZeroPowerShell()
    {
        string applyPath = Path.Combine(RepoRoot, "src", "FluentNet.Core", "Services", "ApplyEngine.cs");
        string source = File.ReadAllText(applyPath);
        Assert.DoesNotContain("powershell.exe", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"NlMtuBytes\"", source, StringComparison.Ordinal);
        Assert.Contains("\"NlMtu\"", source, StringComparison.Ordinal);
        Assert.Contains("NativeWmiClient.ModifyProperty", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Management.Infrastructure", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DiffDialog_UsesDedicatedWideReviewDialog_WithOverriddenMaxWidth()
    {
        string appDir = Path.Combine(RepoRoot, "src", "FluentNet.App");
        string mainCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.xaml.cs"));
        string dialogXamlPath = Path.Combine(appDir, "ReviewChangesDialog.xaml");

        Assert.True(File.Exists(dialogXamlPath), "A dedicated ReviewChangesDialog.xaml is required instead of an inline StackPanel ContentDialog.");
        string dialogXaml = File.ReadAllText(dialogXamlPath);
        XDocument dialogDoc = XDocument.Parse(dialogXaml);
        XElement? maxWidthEl = dialogDoc.Descendants().FirstOrDefault(e => e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "ContentDialogMaxWidth"));
        Assert.NotNull(maxWidthEl);
        Assert.True(double.TryParse(maxWidthEl!.Value, out double maxWidth) && maxWidth >= 820, $"ContentDialogMaxWidth must be >= 820 (actual: {maxWidthEl.Value}).");
        Assert.Contains("ReviewChangesDialog", mainCs);

        string dialogCs = File.ReadAllText(Path.Combine(appDir, "ReviewChangesDialog.xaml.cs"));
        Assert.Contains("\"Apply\"", dialogCs, StringComparison.Ordinal);
        Assert.DoesNotContain("Apply Directly", dialogCs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppIcon_HasTransparentBackground()
    {
        string iconPath = Path.Combine(RepoRoot, "assets", "fluentnet-icon.png");
        Assert.True(File.Exists(iconPath), "assets/fluentnet-icon.png must exist.");

        byte[] png = File.ReadAllBytes(iconPath);
        Assert.True(png.Length > 33);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());

        int pos = 8;
        int width = 0, height = 0;
        byte colorType = 0;
        using var idat = new MemoryStream();
        while (pos + 12 <= png.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos, 4));
            string type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            int dataStart = pos + 8;
            if (type == "IHDR" && len >= 13)
            {
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart, 4));
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart + 4, 4));
                colorType = png[dataStart + 9];
            }
            else if (type == "IDAT")
            {
                idat.Write(png, dataStart, (int)len);
            }
            else if (type == "IEND")
            {
                break;
            }
            pos = dataStart + (int)len + 4;
        }

        Assert.True(width > 0 && height > 0);
        Assert.Equal(6, colorType); // RGBA 8-bit/channel

        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        int rowStride = 1 + width * 4;
        byte[] firstRow = new byte[rowStride];
        int read = zlib.ReadAtLeast(firstRow, rowStride, throwOnEndOfStream: false);
        Assert.Equal(rowStride, read);
        byte filter = firstRow[0];
        byte topLeftAlpha = filter switch
        {
            0 or 2 => firstRow[4],
            1 or 4 => firstRow[4], // left=0, above=0 at pixel (0,0)
            3 => firstRow[4],
            _ => firstRow[4]
        };
        Assert.Equal(0, topLeftAlpha);
    }

    [Fact]
    public void ProfileEngine_SpeedTierOverrides_AdaptAcrossBandwidthTiers()
    {
        var engine = new ProfileEngine();
        IReadOnlyDictionary<string, string> low = engine.BuildSpeedTierOverrides(25);
        IReadOnlyDictionary<string, string> gig = engine.BuildSpeedTierOverrides(1000);

        Assert.Equal("3000", low["tcp.initialrto"]);
        Assert.Equal("1000", gig["tcp.initialrto"]);
        Assert.Equal("InitialWindow", gig["tcp.pacing"]);
        Assert.Equal("0xffffffff", gig["reg.network_throttling"]);
    }

    [Fact]
    public void CimTcpProvider_DecodesNumericEnums_IntoReadableNames()
    {
        Assert.Equal("Disabled", CimTcpProvider.DecodeEnabledDisabled("0"));
        Assert.Equal("Enabled", CimTcpProvider.DecodeEnabledDisabled("1"));
        Assert.Equal("Normal", CimTcpProvider.DecodeAutoTuning("3"));
        Assert.Equal("CUBIC", CimTcpProvider.DecodeCongestion("5"));
        Assert.Equal("BBR2", CimTcpProvider.DecodeCongestion("6"));
        Assert.Equal("InitialWindow", CimTcpProvider.DecodePacingProfile("2"));
    }

    [Fact]
    public void HostDiscoveryService_FiltersFilterDriversAndDisconnectedVirtualAdapters()
    {
        Assert.True(HostDiscoveryService.IsNoiseName("Wi-Fi-Native WiFi Filter Driver-0000", "Intel(R) Wi-Fi 7 BE200-Native WiFi Filter Driver-0000"));
        Assert.True(HostDiscoveryService.IsNoiseName("Local Area Connection* 6", "WAN Miniport (IP)"));
        Assert.False(HostDiscoveryService.IsNoiseName("Wi-Fi", "Intel(R) Wi-Fi 7 BE200 320MHz"));

        var pangpDown = new NetworkAdapterInfo("Ethernet 2", "PANGP Virtual Ethernet Adapter Secure", "{1}", 2, AdapterMediaKind.VirtualOrTunnel, 2000, 1500, false, false, null, null, Array.Empty<AdapterAdvancedPropertyInfo>());
        var btDown = new NetworkAdapterInfo("Bluetooth Network Connection", "Bluetooth Device (Personal Area Network)", "{2}", 3, AdapterMediaKind.VirtualOrTunnel, 3, 1500, false, false, "169.254.144.35", null, Array.Empty<AdapterAdvancedPropertyInfo>());
        var wifiUp = new NetworkAdapterInfo("Wi-Fi", "Intel(R) Wi-Fi 7 BE200 320MHz", "{3}", 4, AdapterMediaKind.WiFi, 702, 1500, true, false, "192.168.29.135", null, Array.Empty<AdapterAdvancedPropertyInfo>());

        Assert.True(HostDiscoveryService.IsGhostSecondaryAdapter(pangpDown));
        Assert.True(HostDiscoveryService.IsGhostSecondaryAdapter(btDown));
        Assert.False(HostDiscoveryService.IsGhostSecondaryAdapter(wifiUp));
    }

    [Fact]
    public void DnsOptimizerService_GradesLatencySweepsAccurately()
    {
        Assert.Equal("A+", DnsOptimizerService.GradeLatencySweep(new LatencySweepResult("1.1.1.1", 4, 4, 0, 4, 6, 8, 1.2)));
        Assert.Equal("A", DnsOptimizerService.GradeLatencySweep(new LatencySweepResult("8.8.8.8", 4, 4, 0, 28, 34, 41, 4.5)));
        Assert.Equal("F", DnsOptimizerService.GradeLatencySweep(new LatencySweepResult("dead", 4, 0, 100, 0, 0, 0, 0)));
    }
}

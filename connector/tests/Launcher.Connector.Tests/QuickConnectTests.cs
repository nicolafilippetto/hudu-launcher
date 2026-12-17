using Launcher.Connector.Core;
using Launcher.Connector.Core.Serial;

namespace Launcher.Connector.Tests;

public sealed class SerialPortsTests
{
    private static readonly SerialPortInfo Amt = new("COM3", "Intel(R) Active Management Technology - SOL (COM3)", @"PCI\VEN_8086&DEV_A13D&SUBSYS_00000000\3&11583659&0&B3", "Ports");
    private static readonly SerialPortInfo Bluetooth = new("COM7", "Collegamento seriale standard tramite Bluetooth (COM7)", @"BTHENUM\{00001101-0000-1000-8000-00805F9B34FB}_LOCALMFG&0000\7&1D80F2C6&0&000000000000_00000000", "Ports");
    private static readonly SerialPortInfo Ftdi = new("COM5", "USB Serial Port (COM5)", @"FTDIBUS\VID_0403+PID_6001+A50285BIA\0000", "Ports");
    private static readonly SerialPortInfo Cisco = new("COM9", "Cisco Serial (COM9)", @"USB\VID_05A6&PID_0009\5&2C1E7A3&0&2", "Ports");
    private static readonly SerialPortInfo Prolific = new("COM4", "Prolific USB-to-Serial Comm Port (COM4)", @"USB\VID_067B&PID_2303\6&1A2B3C&0&1", "Ports");
    private static readonly SerialPortInfo BuiltIn = new("COM1", "Porta di comunicazione (COM1)", @"ACPI\PNP0501\0", "Ports");
    private static readonly SerialPortInfo Modem = new("COM6", "Modem USB (COM6)", @"USB\VID_12D1&PID_1001\1", "Modem");

    [Fact]
    public void Intel_amt_and_bluetooth_are_never_proposed()
    {
        var ranked = SerialPorts.Rank([Amt, Bluetooth, Modem]);
        Assert.All(ranked, port => Assert.Equal(SerialPortKind.NotAConsole, port.Kind));
        Assert.Null(SerialPorts.Best(ranked));
        Assert.EndsWith("(non è una console)", ranked[0].Label, StringComparison.Ordinal);
    }

    [Fact]
    public void Proposes_the_console_cable_then_known_adapters_then_the_pc_port()
    {
        var ranked = SerialPorts.Rank([Amt, BuiltIn, Prolific, Ftdi, Cisco, Bluetooth]);
        Assert.Equal(["COM9", "COM5", "COM4", "COM1", "COM7", "COM3"], ranked.Select(p => p.Port));
        Assert.Equal("COM9", SerialPorts.Best(ranked)?.Port);
    }

    [Fact]
    public void The_adapter_used_last_time_wins_even_on_another_com()
    {
        var moved = Ftdi with { Port = "COM11" };
        var ranked = SerialPorts.Rank([Cisco, moved], lastDeviceKey: Ftdi.DeviceKey);
        Assert.Equal("COM11", SerialPorts.Best(ranked)?.Port);
        Assert.True(ranked[0].LastUsed);
        Assert.Contains("usata l'ultima volta", ranked[0].Label, StringComparison.Ordinal);
    }

    [Fact]
    public void Between_equal_ports_the_highest_number_is_the_newest_adapter()
    {
        var ranked = SerialPorts.Rank([Prolific, Prolific with { Port = "COM12", InstanceId = @"USB\VID_067B&PID_2303\9" }]);
        Assert.Equal("COM12", ranked[0].Port);
    }

    [Fact]
    public void Without_device_information_the_ports_are_still_listed()
    {
        var ranked = SerialPorts.Rank([new SerialPortInfo("COM1"), new SerialPortInfo("COM3")], lastPort: "COM1");
        Assert.Equal("COM1", SerialPorts.Best(ranked)?.Port);
        Assert.Equal("COM1", ranked[0].Label.Split(' ')[0]);
    }

    [Fact]
    public void Finds_the_adapter_just_plugged_in() =>
        Assert.Equal(["COM8"], SerialPorts.Arrived(["COM1", "COM3"], ["COM1", "com3", "COM8"]));

    [Theory]
    [InlineData("COM1", true)]
    [InlineData("com12", true)]
    [InlineData("COM0", false)]
    [InlineData("COM1;calc", false)]
    [InlineData(@"\\.\COM1", false)]
    [InlineData("LPT1", false)]
    public void Accepts_only_com_port_names(string name, bool valid) => Assert.Equal(valid, SerialPorts.IsPortName(name));

    [Fact]
    public void Remembers_speed_and_format_but_not_invalid_values()
    {
        var options = new SerialOptions("COM5", 115200, 8, SerialParity.Even, 2, SerialFlow.RtsCts);
        var restored = SerialOptions.FromSetting("COM7", options.ToSetting());
        Assert.Equal(options with { Port = "COM7" }, restored);
        Assert.Equal("115200 8E2 RTS/CTS", restored.Summary);
        Assert.Equal(9600, SerialOptions.FromSetting("COM7", "99999999,8,None,1,None").BaudRate);
        Assert.Equal("9600 8N1", SerialOptions.FromSetting("COM7", "garbage").Summary);
    }

    [Fact]
    public void Description_drops_the_port_windows_adds()
    {
        Assert.Equal("USB Serial Port", SerialPorts.CleanDescription("USB Serial Port (COM5)", "COM5"));
        Assert.Equal("USB Serial Port", SerialPorts.CleanDescription("@oem12.inf,%ftdi.desc%;USB Serial Port", "COM5"));
    }
}

public sealed class QuickConnectTests
{
    [Fact]
    public void PortalCannotOpenASerialPort()
    {
        var serial = QuickConnect.CreateSerial(new SerialOptions("COM3"), null, null);
        Assert.Throws<PortalException>(() => PortalClient.FromPortal(serial));
        Assert.Throws<PortalException>(() => PortalClient.FromPortal(serial with { Protocol = ConnectionProtocol.Ssh }));

        var ssh = QuickConnect.Create(ConnectionProtocol.Ssh, new TargetInfo("192.0.2.10", 22), null, null, null);
        Assert.Same(ssh, PortalClient.FromPortal(ssh));
    }

    [Theory]
    [InlineData(ConnectionProtocol.Ssh, "server.example.com", "", "server.example.com", 22)]
    [InlineData(ConnectionProtocol.Ssh, "192.0.2.10:2222", "", "192.0.2.10", 2222)]
    [InlineData(ConnectionProtocol.Rdp, "192.0.2.10", "3390", "192.0.2.10", 3390)]
    [InlineData(ConnectionProtocol.Telnet, "[2001:db8::1]:2323", "", "2001:db8::1", 2323)]
    [InlineData(ConnectionProtocol.Ssh, "2001:db8::1", "", "2001:db8::1", 22)]
    [InlineData(ConnectionProtocol.Ftp, "nas", "", "nas", 21)]
    public void Parses_addresses(ConnectionProtocol protocol, string address, string port, string host, int expectedPort)
    {
        var (target, _, error) = QuickConnect.ParseAddress(protocol, address, port);
        Assert.Null(error);
        Assert.Equal(new TargetInfo(host, expectedPort), target);
    }

    [Theory]
    [InlineData("")]
    [InlineData("server:abc")]
    [InlineData("server:70000")]
    [InlineData("a b")]
    [InlineData("[2001:db8::1")]
    [InlineData("host;rm -rf")]
    public void Rejects_invalid_addresses(string address) => Assert.NotNull(QuickConnect.ParseAddress(ConnectionProtocol.Ssh, address, "").Error);

    [Fact]
    public void Rejects_an_invalid_port_field() => Assert.NotNull(QuickConnect.ParseAddress(ConnectionProtocol.Ssh, "server", "0").Error);

    [Fact]
    public void Accepts_full_web_addresses_but_not_credentials_inside()
    {
        var (target, url, error) = QuickConnect.ParseAddress(ConnectionProtocol.Https, "https://192.0.2.10:8443/admin", "");
        Assert.Null(error);
        Assert.Equal(new TargetInfo("192.0.2.10", 8443), target);
        Assert.Equal("https://192.0.2.10:8443/admin", url);
        Assert.NotNull(QuickConnect.ParseAddress(ConnectionProtocol.Https, "https://user:pass@192.0.2.10/", "").Error);
        Assert.NotNull(QuickConnect.ParseAddress(ConnectionProtocol.Https, "file:///c:/windows", "").Error);
    }

    [Fact]
    public void Creates_a_direct_connection_without_saving_anything()
    {
        var info = QuickConnect.Create(ConnectionProtocol.Ssh, new TargetInfo("192.0.2.10", 22), null, " admin ", "segreta");
        Assert.True(info.IsDirect);
        Assert.Equal("admin", info.Credential?.Username);
        Assert.Equal("local-192.0.2.10-22", info.HostKeyAlias);
        Assert.Equal("connessione diretta", info.Route);

        var web = QuickConnect.Create(ConnectionProtocol.Https, new TargetInfo("192.0.2.10", 443), null, null, null);
        Assert.Equal("https://192.0.2.10:443/", web.WebOrDefault.Url);
        Assert.Null(web.Credential);
    }

    [Fact]
    public void Serial_connections_describe_the_port()
    {
        var info = QuickConnect.CreateSerial(new SerialOptions("COM5"), null, null);
        Assert.Equal(ConnectionProtocol.Serial, info.Protocol);
        Assert.Equal("COM5 9600 8N1", info.Address);
        Assert.Equal("porta seriale", info.Route);
        Assert.Null(info.Credential);
    }
}

using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace ScreenCast;

/// <summary>Uma TV / leitor DLNA (UPnP MediaRenderer) encontrado na rede.</summary>
public sealed record DlnaDevice(
    string Udn,
    string Name,
    string Manufacturer,
    string Model,
    IPAddress Address,
    Uri AvTransportControl,
    Uri? RenderingControl,
    Uri? IconUrl);

/// <summary>Pesquisa de dispositivos via SSDP (M-SEARCH) e leitura da descrição UPnP.</summary>
public static class DlnaDiscovery
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private static readonly XNamespace Dev = "urn:schemas-upnp-org:device-1-0";
    private static readonly IPEndPoint SsdpGroup = new(IPAddress.Parse("239.255.255.250"), 1900);

    private static readonly string[] SearchTargets =
    [
        "urn:schemas-upnp-org:device:MediaRenderer:1",
        "urn:schemas-upnp-org:service:AVTransport:1",
    ];

    /// <summary>Procura durante <paramref name="duration"/> e chama <paramref name="onFound"/> por cada TV nova.</summary>
    public static async Task SearchAsync(TimeSpan duration, Action<DlnaDevice> onFound, CancellationToken ct)
    {
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var udns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<Task>();
        var gate = new object();

        // Um socket por interface de rede, para o pedido sair pela placa certa.
        var sockets = new List<UdpClient>();
        foreach (var ip in NetUtil.GetLocalAddresses())
        {
            try
            {
                var udp = new UdpClient(new IPEndPoint(IPAddress.Parse(ip), 0));
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                sockets.Add(udp);
            }
            catch { }
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(duration);

            foreach (var udp in sockets)
            {
                foreach (var st in SearchTargets)
                {
                    var msg = Encoding.ASCII.GetBytes(
                        "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\n" +
                        $"MX: 2\r\nST: {st}\r\nUSER-AGENT: Windows/10 UPnP/1.1 ScreenCast/1.0\r\n\r\n");
                    for (int i = 0; i < 2; i++)
                        try { await udp.SendAsync(msg, msg.Length, SsdpGroup); } catch { }
                }
            }

            var receivers = sockets.Select(udp => Task.Run(async () =>
            {
                while (!timeout.IsCancellationRequested)
                {
                    UdpReceiveResult res;
                    try { res = await udp.ReceiveAsync(timeout.Token); }
                    catch { break; }

                    var location = Header(Encoding.ASCII.GetString(res.Buffer), "LOCATION");
                    if (location == null) continue;
                    lock (gate)
                    {
                        if (!locations.Add(location)) continue;
                        pending.Add(Task.Run(async () =>
                        {
                            var dev = await DescribeAsync(location, ct);
                            if (dev == null) return;
                            lock (gate) { if (!udns.Add(dev.Udn)) return; }
                            onFound(dev);
                        }, ct));
                    }
                }
            }, ct)).ToList();

            await Task.WhenAll(receivers);
            Task[] waits;
            lock (gate) waits = pending.ToArray();
            await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(5), ct).ContinueWith(_ => { });
        }
        finally
        {
            foreach (var s in sockets) s.Dispose();
        }
    }

    private static string? Header(string response, string name)
    {
        foreach (var line in response.Split("\r\n"))
        {
            int i = line.IndexOf(':');
            if (i > 0 && line[..i].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return line[(i + 1)..].Trim();
        }
        return null;
    }

    private static async Task<DlnaDevice?> DescribeAsync(string location, CancellationToken ct)
    {
        try
        {
            var baseUri = new Uri(location);
            var xml = XDocument.Parse(await Http.GetStringAsync(baseUri, ct));
            var urlBase = xml.Root?.Element(Dev + "URLBase")?.Value;
            if (!string.IsNullOrWhiteSpace(urlBase) && Uri.TryCreate(urlBase, UriKind.Absolute, out var ub)) baseUri = ub;

            foreach (var device in xml.Descendants(Dev + "device"))
            {
                var services = device.Element(Dev + "serviceList")?.Elements(Dev + "service").ToList() ?? [];
                Uri? Control(string type) => services
                    .Where(s => (s.Element(Dev + "serviceType")?.Value ?? "").StartsWith(type, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Element(Dev + "controlURL")?.Value)
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .Select(u => new Uri(baseUri, u))
                    .FirstOrDefault();

                var av = Control("urn:schemas-upnp-org:service:AVTransport:");
                if (av == null) continue;

                var icon = device.Element(Dev + "iconList")?.Elements(Dev + "icon")
                    .Select(i => new
                    {
                        Url = i.Element(Dev + "url")?.Value,
                        Mime = i.Element(Dev + "mimetype")?.Value ?? "",
                        W = int.TryParse(i.Element(Dev + "width")?.Value, out var w) ? w : 0,
                    })
                    .Where(i => !string.IsNullOrWhiteSpace(i.Url))
                    .OrderByDescending(i => i.Mime.Contains("png"))
                    .ThenByDescending(i => i.W)
                    .FirstOrDefault();

                var name = device.Element(Dev + "friendlyName")?.Value?.Trim() ?? "TV";
                if (name.StartsWith("[TV]")) name = name[4..].Trim();

                var host = Dns.GetHostAddresses(baseUri.Host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                           ?? IPAddress.Parse(new Uri(location).Host);

                return new DlnaDevice(
                    device.Element(Dev + "UDN")?.Value ?? location,
                    name,
                    device.Element(Dev + "manufacturer")?.Value?.Trim() ?? "",
                    device.Element(Dev + "modelName")?.Value?.Trim() ?? "",
                    host,
                    av,
                    Control("urn:schemas-upnp-org:service:RenderingControl:"),
                    icon?.Url != null ? new Uri(baseUri, icon.Url) : null);
            }
        }
        catch { }
        return null;
    }
}

/// <summary>Comandos UPnP AVTransport (SOAP) para pôr a TV a reproduzir o nosso stream.</summary>
public static class DlnaController
{
    private const string AvT = "urn:schemas-upnp-org:service:AVTransport:1";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>Flags DLNA (8 dígitos hex): streaming + background + stall + DLNA 1.5.</summary>
    public const string Flags = "01700000";

    public static async Task PlayAsync(DlnaDevice device, string streamUrl, string mime, CancellationToken ct)
    {
        // Samsung: pré-carrega o leitor de vídeo — mediu-se ~1 s a menos de arranque e de atraso.
        // Outras TVs respondem com erro, que é ignorado.
        try { await SoapAsync(device.AvTransportControl, AvT, "X_PlayerAppHint",
                "<InstanceID>0</InstanceID><UpnpClass>object.item.videoItem</UpnpClass><PlayerHint>load</PlayerHint>", ct); } catch { }

        // Algumas TVs recusam um novo URI enquanto estão a reproduzir — pára primeiro (ignora erros).
        try { await StopAsync(device, ct); } catch { }

        var flags = $"DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS={Flags}000000000000000000000000";
        var didl =
            "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
            "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns:dlna=\"urn:schemas-dlna-org:metadata-1-0/\">" +
            "<item id=\"screencast\" parentID=\"0\" restricted=\"1\">" +
            "<dc:title>Ecrã do PC</dc:title><upnp:class>object.item.videoItem</upnp:class>" +
            $"<res protocolInfo=\"http-get:*:{mime}:{flags}\">{SecurityElement.Escape(streamUrl)}</res>" +
            "</item></DIDL-Lite>";

        await SoapAsync(device.AvTransportControl, AvT, "SetAVTransportURI",
            $"<InstanceID>0</InstanceID><CurrentURI>{SecurityElement.Escape(streamUrl)}</CurrentURI>" +
            $"<CurrentURIMetaData>{SecurityElement.Escape(didl)}</CurrentURIMetaData>", ct);

        await SoapAsync(device.AvTransportControl, AvT, "Play", "<InstanceID>0</InstanceID><Speed>1</Speed>", ct);
    }

    public static Task StopAsync(DlnaDevice device, CancellationToken ct) =>
        SoapAsync(device.AvTransportControl, AvT, "Stop", "<InstanceID>0</InstanceID>", ct);

    /// <summary>Chama uma ação AVTransport e devolve os campos da resposta (nome → valor).</summary>
    public static async Task<Dictionary<string, string>> QueryAsync(DlnaDevice device, string action, CancellationToken ct)
    {
        var xml = await SoapAsync(device.AvTransportControl, AvT, action, "<InstanceID>0</InstanceID>", ct);
        var resp = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == action + "Response");
        return resp?.Elements().ToDictionary(e => e.Name.LocalName, e => e.Value) ?? [];
    }

    private static async Task<string> SoapAsync(Uri control, string serviceType, string action, string args, CancellationToken ct)
    {
        var body =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            $"<s:Body><u:{action} xmlns:u=\"{serviceType}\">{args}</u:{action}></s:Body></s:Envelope>";

        using var req = new HttpRequestMessage(HttpMethod.Post, control)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        req.Content.Headers.ContentType!.CharSet = "\"utf-8\"";
        req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{serviceType}#{action}\"");

        using var res = await Http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        bool isQuery = action.StartsWith("Get") || action.StartsWith("X_DLNA_Get");
        if (!isQuery) Log.Write($"SOAP {action} → {(int)res.StatusCode}");
        if (!res.IsSuccessStatusCode)
        {
            Log.Write($"SOAP {action} erro: {text}");
            string? desc = null;
            try { desc = XDocument.Parse(text).Descendants().FirstOrDefault(e => e.Name.LocalName == "errorDescription")?.Value; } catch { }
            throw new InvalidOperationException($"A TV recusou o comando {action} ({(int)res.StatusCode}{(desc != null ? ": " + desc : "")}).");
        }
        return text;
    }
}

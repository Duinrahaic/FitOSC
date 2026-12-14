using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FitOSC.Services.Diagnostics;

/// <summary>
/// Removes personal details from the files in a diagnostics bundle: the Windows account and PC names, keys and tokens,
/// the network half of LAN addresses, the device-specific half of Bluetooth addresses, and other devices that mDNS discovery finds on the network.
/// One instance scrubs one bundle, so a host name gets the same placeholder in every file.
/// </summary>
public sealed partial class DiagnosticsScrubber
{
    /// <summary>
    /// The first half of a Bluetooth address names the chip maker, which tells clone hardware apart. The second half
    /// identifies the user's own treadmill, so it is masked unless this is true.
    /// </summary>
    private const bool KeepFullBluetoothAddresses = false;

    private const string Removed = "<removed>";

    private readonly Regex? _profilePath;
    private readonly Regex? _machineName;
    private readonly IReadOnlyDictionary<string, string> _literals;
    private readonly Dictionary<string, string> _hostNames = new();

    // Every Bluetooth address seen in the bundle so far, as 12 hex digits, most significant first.
    private readonly HashSet<string> _bluetoothAddresses = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="secrets">Values to remove wherever they appear, such as API and encryption keys.</param>
    /// <param name="hosts">Configured host names or addresses. Addresses are masked like any LAN address; names get a placeholder.</param>
    public DiagnosticsScrubber(IEnumerable<string?> secrets, IEnumerable<string?> hosts)
    {
        var accountNames = new[] { Environment.UserName, Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => name.Length)
            .Select(Regex.Escape)
            .ToList();
        if (accountNames.Count > 0)
            _profilePath = new Regex($@"(?i)([\\/]Users[\\/]{{1,2}})(?:{string.Join('|', accountNames)})(?=\W|$)");

        if (Environment.MachineName.Length >= 2)
            _machineName = new Regex($@"(?i)\b{Regex.Escape(Environment.MachineName)}\b");

        var literals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var secret in secrets.Where(value => !string.IsNullOrWhiteSpace(value)))
            literals[secret!.Trim()] = Removed;
        foreach (var host in hosts.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim()))
        {
            // A name that only contains an address, such as alice-192.168.1.2.local, is still a name.
            if (Ipv4().Match(host) is not { Success: true } address || address.Length != host.Length)
                literals[host] = HostPlaceholder(host);
        }
        _literals = literals;
    }

    public string ScrubText(string text)
    {
        var lines = text.Split('\n').Where(line => !IsOtherNetworkDevice(line));
        var result = string.Join('\n', lines);

        // Longest first, so a value that contains another is replaced whole.
        foreach (var (literal, replacement) in _literals.OrderByDescending(pair => pair.Key.Length))
            result = result.Replace(literal, replacement, StringComparison.OrdinalIgnoreCase);

        result = TokenParameter().Replace(result, $"$1={Removed}");
        if (_profilePath is not null)
            result = _profilePath.Replace(result, "$1<user>");
        if (_machineName is not null)
            result = _machineName.Replace(result, "<pc>");
        result = Ipv4().Replace(result, match => IsLanAddress(match) ? MaskLanAddress(match.Value) : match.Value);
        if (!KeepFullBluetoothAddresses)
        {
            result = MaskBareBluetoothAddresses(result);
            result = BluetoothAddress().Replace(result, match => $"{match.Groups["maker"].Value}{match.Groups["sep"].Value}xx{match.Groups["sep"].Value}xx{match.Groups["sep"].Value}xx");
        }
        return result;
    }

    /// <summary>
    /// Masks the addresses written as AA:BB:CC:DD:EE:FF in this file or an earlier one where they also appear as bare hex,
    /// in either byte order, as raw Bluetooth data carries them: 5450003DC7DF becomes 545000xxxxxx and DFC73D005054
    /// becomes xxxxxx005054.
    /// </summary>
    private string MaskBareBluetoothAddresses(string text)
    {
        foreach (Match match in BluetoothAddress().Matches(text))
        {
            var address = match.Value.Replace(":", "").Replace("-", "").ToUpperInvariant();
            if (address.Distinct().Count() > 1)
                _bluetoothAddresses.Add(address);
        }

        foreach (var address in _bluetoothAddresses)
        {
            var reversed = string.Concat(Enumerable.Range(0, 6).Reverse().Select(index => address.Substring(index * 2, 2)));
            text = text.Replace(address, $"{address[..6]}xxxxxx", StringComparison.OrdinalIgnoreCase)
                .Replace(reversed, $"xxxxxx{reversed[6..]}", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    /// <summary>
    /// Replaces every key-like property with a marker before the text scrub, so a key in a field the scrubber
    /// doesn't know about is still removed.
    /// </summary>
    public string ScrubSettings(string json)
    {
        var root = JsonNode.Parse(json);
        if (root is not null)
            RemoveKeys(root);
        return ScrubText(root?.ToJsonString(SettingsJson) ?? json);
    }

    private static readonly JsonSerializerOptions SettingsJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static void RemoveKeys(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj.ToList())
                {
                    if (value is JsonValue && IsSecretName(name) && value.ToString().Length > 0)
                        obj[name] = Removed;
                    else if (value is not null)
                        RemoveKeys(value);
                }
                break;
            case JsonArray array:
                foreach (var item in array.OfType<JsonNode>())
                    RemoveKeys(item);
                break;
        }
    }

    private static bool IsSecretName(string name) =>
        name.Contains("key", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase);

    // mDNS discovery logs every service on the network, named after other people's devices. Only VRChat's matter.
    private static bool IsOtherNetworkDevice(string line) =>
        line.Contains("OSCQueryMDNS:", StringComparison.Ordinal)
        && (line.Contains("Found service", StringComparison.Ordinal) || line.Contains("Goodbye message", StringComparison.Ordinal))
        && !line.Contains("VRChat", StringComparison.OrdinalIgnoreCase);

    private static bool IsLanAddress(Match match)
    {
        var octets = match.Value.Split('.').Select(int.Parse).ToArray();
        if (octets.Any(octet => octet > 255))
            return false;
        return octets[0] switch
        {
            10 => true,
            172 => octets[1] is >= 16 and <= 31,
            192 => octets[1] == 168,
            169 => octets[1] == 254,
            100 => octets[1] is >= 64 and <= 127,
            _ => false
        };
    }

    // The first two numbers place the network; the last two tell its devices apart, such as two ESPHome relays.
    private static string MaskLanAddress(string address)
    {
        var octets = address.Split('.');
        return $"XXX.XXX.{octets[2]}.{octets[3]}";
    }

    private string HostPlaceholder(string name)
    {
        if (!_hostNames.TryGetValue(name, out var placeholder))
        {
            placeholder = $"<host-{_hostNames.Count + 1}>";
            _hostNames[name] = placeholder;
        }
        return placeholder;
    }

    [GeneratedRegex(@"(?<![\d.])\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}(?![\d.]*\d)")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"\b(?<maker>[0-9A-Fa-f]{2}(?<sep>[:-])[0-9A-Fa-f]{2}\k<sep>[0-9A-Fa-f]{2})\k<sep>[0-9A-Fa-f]{2}\k<sep>[0-9A-Fa-f]{2}\k<sep>[0-9A-Fa-f]{2}\b")]
    private static partial Regex BluetoothAddress();

    [GeneratedRegex(@"(?i)\b(\w*(?:token|key|secret|password))=[^&\s""'#]+")]
    private static partial Regex TokenParameter();
}

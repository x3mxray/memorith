using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Memorith.Connectors.Sitecore;
using Memorith.Core.Cdp;

namespace Memorith.Workers;

/// <summary>
/// The manual check of the CDP connection (T4.1, T4.2) with the <c>Cdp</c> configuration. Prints each step; exit code 0
/// when every step worked.
/// <list type="bullet">
/// <item><c>cdp-check --guest &lt;guestRef&gt; [--write]</c> reads the guest and Memorith's data extension (standalone
/// CDP); with <c>--write</c> it sets the key <see cref="CheckKey"/>, reads it back and deletes it again, so no trait is
/// touched.</item>
/// <item><c>cdp-check --browser &lt;browserId&gt; --event</c> sends one <c>MEMORITH_CHECK</c> custom event through the
/// Edge proxy.</item>
/// <item><c>cdp-check --browser &lt;browserId&gt; --trait key=value [--trait ...]</c> sends one
/// <see cref="CdpTraitEvents.EventType"/> event carrying those keys (an empty value clears a key), the shape the CDP
/// sync's event sink sends (spike S1, ADR-0018).</item>
/// <item><c>cdp-check --browser &lt;browserId&gt; --read [--personalization &lt;friendlyId&gt;]</c> runs a SitecoreAI
/// headless personalization for the browser through Edge <c>callFlows</c> (default <see cref="DefaultPersonalization"/>,
/// the template in <c>samples/verticals/travel/sitecore/personalizations/memory-traits.js</c>) and prints what it
/// returns: with that template, the latest <c>MEMORITH_TRAITS</c> snapshot on the visitor's profile.</item>
/// </list>
/// </summary>
internal static class CdpCheckCommand
{
    public const string Name = "cdp-check";

    /// <summary>The only key the write check sets, and deletes again.</summary>
    public const string CheckKey = "memorithCheck";

    /// <summary>The headless personalization <c>--read</c> runs when none is named.</summary>
    public const string DefaultPersonalization = "memorith_traits";

    // Console output only, never HTML: the relaxed encoder prints "family 2+2" instead of "family 2+2".
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(IHost host, string[] args)
    {
        using (host)
        {
            if (!TryParse(args, out var options, out var error))
            {
                await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync(
                    $"Usage: {Name} --guest <guestRef> [--write] | {Name} --browser <browserId> --event | " +
                    $"{Name} --browser <browserId> --trait <key>=<value> [--trait ...] | {Name} --browser <browserId> --read [--personalization <friendlyId>]").ConfigureAwait(false);
                return 2;
            }

            var cdp = host.Services.GetRequiredService<ICdpClient>();
            var ct = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            try
            {
                if (options.Browser is null)
                {
                    return await CheckGuestAsync(cdp, options.Guest!, options.Write, ct).ConfigureAwait(false);
                }

                if (options.Read)
                {
                    return await ReadAsync(cdp, options.Browser, options.Personalization ?? DefaultPersonalization, ct).ConfigureAwait(false);
                }

                return options.Traits.Count > 0
                    ? await SendTraitsAsync(cdp, options.Browser, options.Traits, ct).ConfigureAwait(false)
                    : await SendEventAsync(cdp, options.Browser, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CdpException or InvalidOperationException or ArgumentException)
            {
                await Console.Error.WriteLineAsync($"FAILED: {ex.Message}").ConfigureAwait(false);
                return 1;
            }
        }
    }

    private static async Task<int> CheckGuestAsync(ICdpClient cdp, string guestRef, bool write, CancellationToken ct)
    {
        var guest = await cdp.GetGuestAsync(guestRef, ct).ConfigureAwait(false);
        if (guest is null)
        {
            await Console.Out.WriteLineAsync($"guest {guestRef}: not found (an anonymous guest may appear only after its session is processed)").ConfigureAwait(false);
            return 1;
        }

        await Console.Out.WriteLineAsync($"guest {guest.Ref}: type {guest.GuestType ?? "?"}, {guest.Identifiers.Count} identifier(s)").ConfigureAwait(false);
        await PrintExtensionAsync(cdp, guestRef, "extension before", ct).ConfigureAwait(false);
        if (!write)
        {
            return 0;
        }

        var stamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var outcome = await cdp.UpsertDataExtensionAsync(guestRef, new Dictionary<string, object> { [CheckKey] = stamp }, ct).ConfigureAwait(false);
        await Console.Out.WriteLineAsync($"write {CheckKey} = {stamp}: {outcome}").ConfigureAwait(false);
        var after = await PrintExtensionAsync(cdp, guestRef, "extension after write", ct).ConfigureAwait(false);
        var readBack = after is not null && after.TryGetValue(CheckKey, out var value) && Equals(value, stamp);
        await Console.Out.WriteLineAsync($"read back: {(readBack ? "ok" : "MISMATCH")}").ConfigureAwait(false);

        var deleted = await cdp.DeleteDataExtensionKeysAsync(guestRef, [CheckKey], ct).ConfigureAwait(false);
        var final = await PrintExtensionAsync(cdp, guestRef, "extension after delete", ct).ConfigureAwait(false);
        var gone = final is null || !final.ContainsKey(CheckKey);
        await Console.Out.WriteLineAsync($"delete {CheckKey}: {(deleted && gone ? "ok" : "FAILED")}").ConfigureAwait(false);
        return outcome != CdpExtensionWrite.GuestNotFound && readBack && deleted && gone ? 0 : 1;
    }

    private static async Task<IReadOnlyDictionary<string, object>?> PrintExtensionAsync(ICdpClient cdp, string guestRef, string label, CancellationToken ct)
    {
        var values = await cdp.GetDataExtensionAsync(guestRef, ct).ConfigureAwait(false);
        var text = values is null
            ? "none"
            : values.Count == 0 ? "empty" : string.Join(", ", values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}"));
        await Console.Out.WriteLineAsync($"{label}: {text}").ConfigureAwait(false);
        return values;
    }

    private static async Task<int> SendEventAsync(ICdpClient cdp, string browserId, CancellationToken ct)
    {
        var reference = await cdp.SendEventAsync(
            new CdpEvent(browserId, "MEMORITH_CHECK", new Dictionary<string, object> { ["source"] = "memorith-check" }), ct).ConfigureAwait(false);
        await Console.Out.WriteLineAsync($"event MEMORITH_CHECK for browser {browserId}: accepted, ref {reference}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> SendTraitsAsync(ICdpClient cdp, string browserId, IReadOnlyDictionary<string, object> traits, CancellationToken ct)
    {
        var reference = await cdp.SendEventAsync(new CdpEvent(browserId, CdpTraitEvents.EventType, traits), ct).ConfigureAwait(false);
        var text = string.Join(", ", traits.Select(t => $"{t.Key}={t.Value}"));
        await Console.Out.WriteLineAsync($"event {CdpTraitEvents.EventType} ({text}) for browser {browserId}: accepted, ref {reference}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ReadAsync(ICdpClient cdp, string browserId, string friendlyId, CancellationToken ct)
    {
        var json = await cdp.RunPersonalizationAsync(browserId, friendlyId, ct).ConfigureAwait(false);
        if (json is null)
        {
            await Console.Out.WriteLineAsync(
                $"personalization {friendlyId}: not found for this site (create it as a headless personalization and publish it to Live; Cdp:Events:SiteId must be the site's analytics identifier)").ConfigureAwait(false);
            return 1;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("eventType", out _))
        {
            // The memory-traits.js shape: summarize the latest snapshot first. SitecoreAI drops a null `latest`.
            var count = root.TryGetProperty("eventCount", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
            if (!root.TryGetProperty("latest", out var latest) || latest.ValueKind != JsonValueKind.Object)
            {
                await Console.Out.WriteLineAsync($"{CdpTraitEvents.EventType}: none on this visitor's profile").ConfigureAwait(false);
            }
            else
            {
                var at = latest.TryGetProperty("createdAt", out var created) ? created.ToString() : "?";
                var traits = latest.TryGetProperty("traits", out var t) && t.ValueKind == JsonValueKind.Object
                    ? string.Join(", ", t.EnumerateObject().Select(p => $"{p.Name}={p.Value}"))
                    : string.Empty;
                await Console.Out.WriteLineAsync($"latest {CdpTraitEvents.EventType} ({count} in all) at {at}: {(traits.Length == 0 ? "empty" : traits)}").ConfigureAwait(false);
            }
        }

        await Console.Out.WriteLineAsync($"personalization {friendlyId} returned:").ConfigureAwait(false);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(root, Indented)).ConfigureAwait(false);
        return 0;
    }

    internal sealed record Options(string? Guest, string? Browser, bool Write, IReadOnlyDictionary<string, object> Traits, bool Read = false, string? Personalization = null);

    internal static bool TryParse(string[] args, out Options options, out string error)
    {
        string? guest = null, browser = null, personalization = null;
        bool write = false, sendEvent = false, read = false;
        var traits = new Dictionary<string, object>(StringComparer.Ordinal);
        error = string.Empty;
        options = new Options(null, null, false, traits);
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--guest" when i + 1 < args.Length:
                    guest = args[++i];
                    break;
                case "--browser" when i + 1 < args.Length:
                    browser = args[++i];
                    break;
                case "--write":
                    write = true;
                    break;
                case "--event":
                    sendEvent = true;
                    break;
                case "--read":
                    read = true;
                    break;
                case "--personalization" when i + 1 < args.Length:
                    personalization = args[++i];
                    break;
                case "--trait" when i + 1 < args.Length:
                    var pair = args[++i];
                    var eq = pair.IndexOf('=', StringComparison.Ordinal);
                    var key = eq < 0 ? pair : pair[..eq];
                    if (eq < 0 || !CdpKeys.IsValid(key))
                    {
                        error = $"--trait needs <key>=<value> with an alphanumeric camelCase key, not '{pair}'.";
                        return false;
                    }

                    traits[key] = pair[(eq + 1)..];
                    break;
                default:
                    error = $"Unexpected argument '{args[i]}'.";
                    return false;
            }
        }

        if (guest is null == (browser is null))
        {
            error = "Give either --guest <guestRef> or --browser <browserId>.";
            return false;
        }

        if (guest is not null && (sendEvent || traits.Count > 0 || read))
        {
            error = "--event, --trait and --read go with --browser, not --guest.";
            return false;
        }

        if (browser is not null && (sendEvent ? 1 : 0) + (traits.Count > 0 ? 1 : 0) + (read ? 1 : 0) != 1)
        {
            error = "--browser needs one of --event (one MEMORITH_CHECK event), --trait <key>=<value> (one MEMORITH_TRAITS event) or --read (run a headless personalization).";
            return false;
        }

        if (personalization is not null && !read)
        {
            error = "--personalization goes with --read.";
            return false;
        }

        options = new Options(guest, browser, write, traits, read, personalization);
        return true;
    }
}

using System.Globalization;
using Memorith.Connectors.Sitecore;
using Memorith.Core.Cdp;

namespace Memorith.Workers;

/// <summary>
/// <c>cdp-check --guest &lt;guestRef&gt; [--write]</c>, <c>cdp-check --browser &lt;browserId&gt; --event</c> or
/// <c>cdp-check --browser &lt;browserId&gt; --trait key=value [--trait ...]</c>: the manual check of
/// the CDP connection (T4.1) with the <c>Cdp</c> configuration. Reads the guest and Memorith's data extension; with
/// <c>--write</c> it sets the key <see cref="CheckKey"/>, reads it back and deletes it again, so no trait is touched;
/// with <c>--event</c> it sends one <c>MEMORITH_CHECK</c> custom event for the browser through the Edge proxy; with
/// <c>--trait</c> it sends one <see cref="TraitsEventType"/> event carrying those keys (an empty value clears a key), the
/// shape the CDP sync's event sink sends (spike S1, T4.2).
/// Prints each step; exit code 0 when every step worked.
/// </summary>
internal static class CdpCheckCommand
{
    public const string Name = "cdp-check";

    /// <summary>The only key the write check sets, and deletes again.</summary>
    public const string CheckKey = "memorithCheck";

    /// <summary>The custom event type that carries a trait snapshot.</summary>
    public const string TraitsEventType = "MEMORITH_TRAITS";

    public static async Task<int> RunAsync(IHost host, string[] args)
    {
        using (host)
        {
            if (!TryParse(args, out var options, out var error))
            {
                await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"Usage: {Name} --guest <guestRef> [--write] | {Name} --browser <browserId> --event | {Name} --browser <browserId> --trait <key>=<value> [--trait ...]").ConfigureAwait(false);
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
        var reference = await cdp.SendEventAsync(new CdpEvent(browserId, TraitsEventType, traits), ct).ConfigureAwait(false);
        var text = string.Join(", ", traits.Select(t => $"{t.Key}={t.Value}"));
        await Console.Out.WriteLineAsync($"event {TraitsEventType} ({text}) for browser {browserId}: accepted, ref {reference}").ConfigureAwait(false);
        return 0;
    }

    internal sealed record Options(string? Guest, string? Browser, bool Write, IReadOnlyDictionary<string, object> Traits);

    internal static bool TryParse(string[] args, out Options options, out string error)
    {
        string? guest = null, browser = null;
        bool write = false, sendEvent = false;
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

        if (browser is not null && sendEvent == traits.Count > 0)
        {
            error = "--browser needs either --event (one MEMORITH_CHECK event) or --trait <key>=<value> (one MEMORITH_TRAITS event).";
            return false;
        }

        if (guest is not null && (sendEvent || traits.Count > 0))
        {
            error = "--event and --trait go with --browser, not --guest.";
            return false;
        }

        options = new Options(guest, browser, write, traits);
        return true;
    }
}

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Memorith.Core.Catalog;

namespace Memorith.Connectors.Catalog.Json;

/// <summary>The <c>Catalog:Json</c> section.</summary>
public sealed class JsonCatalogSourceOptions
{
    /// <summary>Folder that holds the product files. A relative path is resolved against the working directory.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>File name pattern; several patterns may be separated by <c>;</c> (e.g. <c>*.json;*.jsonl</c>).</summary>
    public string Pattern { get; set; } = "*.json";

    /// <summary>Also read matching files in subfolders.</summary>
    public bool Recursive { get; set; }
}

/// <summary>
/// Reads product records from a folder of JSON files. Each file holds either one JSON array of objects
/// or JSON Lines (one object per line; files ending in <c>.jsonl</c> / <c>.ndjson</c>, or any file whose first
/// character is <c>{</c>). Files are read as streams, so a large feed is never loaded whole. Files are read in
/// ordinal name order. A record that is not an object, a bad JSON line, or a syntax error that ends an array
/// file early is reported as a failed <see cref="CatalogRecord"/>; the other records and files still come through.
/// </summary>
public sealed class JsonFileCatalogSource : ICatalogSource
{
    public const string SourceName = "json";

    private readonly JsonCatalogSourceOptions _options;

    public JsonFileCatalogSource(JsonCatalogSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Path))
        {
            throw new ArgumentException("Catalog:Json:Path is required.", nameof(options));
        }

        _options = options;
    }

    public string Name => SourceName;

    public async IAsyncEnumerable<CatalogRecord> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(_options.Path);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Catalog folder '{root}' (Catalog:Json:Path) does not exist.");
        }

        foreach (var file in FindFiles(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(root, file).Replace('\\', '/');
            var records = IsJsonLines(file) ? ReadLinesAsync(file, name, cancellationToken) : ReadArrayAsync(file, name, cancellationToken);
            await foreach (var record in records.ConfigureAwait(false))
            {
                yield return record;
            }
        }
    }

    private List<string> FindFiles(string root)
    {
        var enumeration = new EnumerationOptions
        {
            MatchType = MatchType.Simple,
            MatchCasing = MatchCasing.CaseInsensitive,
            RecurseSubdirectories = _options.Recursive,
            IgnoreInaccessible = false,
        };

        var patterns = (_options.Pattern ?? string.Empty)
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .DefaultIfEmpty("*.json");

        return patterns
            .SelectMany(pattern => Directory.EnumerateFiles(root, pattern, enumeration))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsJsonLines(string file)
    {
        var extension = Path.GetExtension(file);
        if (extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase) || extension.Equals(".ndjson", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        using var stream = File.OpenRead(file);
        return FirstSignificantByte(stream).Value == '{';
    }

    /// <summary>The first byte after an optional UTF-8 BOM and whitespace and its offset; -1 for an empty file.</summary>
    private static (int Value, long Offset) FirstSignificantByte(Stream stream)
    {
        int b;
        long position = 0;
        while ((b = stream.ReadByte()) != -1)
        {
            var isBom = position < 3 && b is 0xEF or 0xBB or 0xBF;
            if (!isBom && b is not (' ' or '\t' or '\r' or '\n'))
            {
                return (b, position);
            }

            position++;
        }

        return (-1, position);
    }

    private static async IAsyncEnumerable<CatalogRecord> ReadArrayAsync(
        string file,
        string name,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var stream = File.OpenRead(file);
        await using (stream.ConfigureAwait(false))
        {
            var (first, offset) = FirstSignificantByte(stream);
            if (first == -1)
            {
                yield break;
            }

            if (first != '[')
            {
                yield return CatalogRecord.Failed(name, "file is neither a JSON array nor JSON Lines; skipped");
                yield break;
            }

            stream.Position = offset;
            var parser = new ArrayParser();
            var buffer = new byte[64 * 1024];
            var length = 0;
            var final = false;
            var index = 0;
            var elements = new List<JsonElement>();
            while (!parser.Done)
            {
                if (!final)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                    final = read == 0;
                    length += read;
                }

                elements.Clear();
                string? failure = null;
                var consumed = 0;
                try
                {
                    consumed = parser.Parse(buffer.AsSpan(0, length), final, elements);
                }
                catch (JsonException ex)
                {
                    failure = $"invalid JSON ({ex.Message}); the rest of the file is skipped";
                }

                foreach (var element in elements)
                {
                    yield return ToRecord($"{name}[{index++}]", element);
                }

                if (failure is not null)
                {
                    yield return CatalogRecord.Failed($"{name}[{index}]", failure);
                    yield break;
                }

                // Keep the unparsed tail; grow the buffer when one record is larger than it.
                Buffer.BlockCopy(buffer, consumed, buffer, 0, length - consumed);
                length -= consumed;
                if (length == buffer.Length)
                {
                    Array.Resize(ref buffer, buffer.Length * 2);
                }
            }
        }
    }

    /// <summary>
    /// Incremental parser for one top-level JSON array: each call parses every complete element in the data so far
    /// and returns how many bytes it used. Elements parsed before a syntax error are kept in the output list.
    /// </summary>
    private sealed class ArrayParser
    {
        private JsonReaderState _state;
        private bool _started;

        public bool Done { get; private set; }

        public int Parse(ReadOnlySpan<byte> data, bool isFinalBlock, List<JsonElement> output)
        {
            var reader = new Utf8JsonReader(data, isFinalBlock, _state);
            var consumed = 0;
            while (!Done)
            {
                if (!reader.Read())
                {
                    return isFinalBlock ? throw new JsonException("unexpected end of file") : consumed;
                }

                if (!_started)
                {
                    if (reader.TokenType != JsonTokenType.StartArray)
                    {
                        throw new JsonException("expected a JSON array");
                    }

                    _started = true;
                }
                else if (reader.TokenType == JsonTokenType.EndArray)
                {
                    Done = true;
                }
                else if (JsonDocument.TryParseValue(ref reader, out var document))
                {
                    using (document)
                    {
                        output.Add(document.RootElement.Clone());
                    }
                }
                else
                {
                    // The element is not complete yet: resume from before it when more data arrives.
                    return isFinalBlock ? throw new JsonException("unexpected end of file") : consumed;
                }

                consumed = (int)reader.BytesConsumed;
                _state = reader.CurrentState;
            }

            return consumed;
        }
    }

    private static async IAsyncEnumerable<CatalogRecord> ReadLinesAsync(
        string file,
        string name,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lineNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var location = $"{name}:{lineNumber}";
            JsonElement? value = null;
            string? failure = null;
            try
            {
                using var document = JsonDocument.Parse(line);
                value = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                failure = $"invalid JSON ({ex.Message})";
            }

            yield return value is { } element ? ToRecord(location, element) : CatalogRecord.Failed(location, failure!);
        }
    }

    private static CatalogRecord ToRecord(string location, JsonElement value) =>
        value.ValueKind == JsonValueKind.Object
            ? CatalogRecord.Read(location, value)
            : CatalogRecord.Failed(location, $"record is a JSON {value.ValueKind.ToString().ToLowerInvariant()}, not an object");
}

using System.Security.Cryptography;
using System.Text;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

internal sealed record HotwordSelection(string Requested, string[] Accepted, int Skipped)
{
    // The per-stream C API separates phrases with '/', while OnlineRecognizerConfig.HotwordsBuf/HotwordsFile uses newline.
    public string NativeText => string.Join('/', Accepted);
    public string FileLines => string.Join('\n', Accepted);
}

/// <summary>Applies OpenCap 3's character-vocabulary filter before native stream creation.</summary>
internal static class HotwordVocabulary
{
    internal const int MaximumInputLength = 4096;
    internal const int MaximumWords = 50;
    private const int MaximumTokenBytes = 4 * 1024 * 1024;

    internal static HotwordSelection Read(OnlineModelIdentity model, string input, CancellationToken token)
    {
        Validate(input);
        token.ThrowIfCancellationRequested();
        if (input.Length == 0) return new HotwordSelection(input, [], 0);
        using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(model.Tokens);
        if (source.Stream.Length is <= 0 or > MaximumTokenBytes) throw new InvalidDataException("实时词表大小无效。");
        byte[] bytes = new byte[checked((int)source.Stream.Length)];
        source.Stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        source.VerifyUnchanged();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(model.TokensSha256)))
            throw new IOException("实时词表在读取热词时发生变化。");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("实时词表不是有效的 UTF-8。", error); }
        var vocabulary = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in text.Split('\n'))
        {
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 0) vocabulary.Add(fields[0]);
        }
        return Select(input, vocabulary);
    }

    internal static HotwordSelection Select(string input, IReadOnlySet<string> vocabulary)
    {
        Validate(input);
        ArgumentNullException.ThrowIfNull(vocabulary);
        string[] words = input.Split([',', '，', ';', '；', '\n', ' '], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var accepted = new List<string>();
        int skipped = Math.Max(0, words.Length - MaximumWords);
        foreach (string word in words.Take(MaximumWords))
        {
            // '/' is the native per-stream separator and cannot represent one phrase safely.
            bool supported = word.Length <= 128 && !word.Contains('/', StringComparison.Ordinal)
                && !word.StartsWith(':') && !word.Any(char.IsWhiteSpace);
            foreach (Rune value in word.EnumerateRunes())
                if (!vocabulary.Contains(value.ToString())) { supported = false; break; }
            if (!supported) { skipped++; continue; }
            accepted.Add(word);
        }
        return new HotwordSelection(input, accepted.ToArray(), skipped);
    }

    private static void Validate(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length > MaximumInputLength || input.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("热词不能超过 4096 个字符或包含空字符。", nameof(input));
        try { _ = new UTF8Encoding(false, true).GetByteCount(input); }
        catch (EncoderFallbackException error) { throw new ArgumentException("热词包含无效的 Unicode 字符。", nameof(input), error); }
    }
}

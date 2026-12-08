using System.Text;
using System.Text.RegularExpressions;

namespace AgentIsland.Core;

/// 末条回复预览的纯文本清洗与强制脱敏器：
/// - 所有正则强制 50ms 超时；超时或任意异常严格 fail-closed 返回空串 `""`；
/// - 先在安全边界切片（上限 16 KB）并完成全量敏感信息脱敏，再清理 Markdown 噪音并截断至 ≤280 字符（带 `…`）。
public static class ReplyPreviewRedactor
{
    public const int MaxPreviewLength = 280;
    public const int MaxInputSliceLength = 16 * 1024;
    private const int BoundarySlack = 512;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    private static Regex Make(string pattern, RegexOptions options = RegexOptions.None) =>
        new(pattern, options | RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);

    // 1. Private key blocks & standalone headers (PEM & PGP)
    private static readonly Regex PrivateKeyBlock = Make(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----|$)",
        RegexOptions.IgnoreCase);

    // 2a. URI userinfo credentials (e.g. postgresql://user:pass@host, redis://:pass@localhost)
    //     Requires a colon so passwordless ssh://git@github.com is preserved untouched.
    private static readonly Regex UrlUserInfoSecret = Make(
        @"(?<![A-Za-z0-9+.-])([A-Za-z][A-Za-z0-9+.-]{0,31}://[^/:@\s""'<>]{0,256}:)([^/@\s""'<>]+)(@)",
        RegexOptions.IgnoreCase);

    // 2b. Sensitive URL query parameters (run before Markdown link collapsing)
    private static readonly Regex UrlSecretParam = Make(
        @"([?&](?:token|access_token|api_key|apikey|key|secret|auth|sig|signature|password|passwd|pwd|code)=)([!-~-[&#""'<>)\]]]+)",
        RegexOptions.IgnoreCase);

    // 3. Authorization / Bearer / Basic / Token headers
    private static readonly Regex AuthHeaderSecret = Make(
        @"(?<![A-Za-z0-9_])(Authorization\s*:\s*(?:Bearer|Basic|Token)\s+)([!-~-[""'`,;]]+)",
        RegexOptions.IgnoreCase);

    private static readonly Regex BearerSecret = Make(
        @"(?<![A-Za-z0-9_])(Bearer\s+)([A-Za-z0-9._~+/=-]{6,})",
        RegexOptions.IgnoreCase);

    private static readonly Regex BasicOrTokenSecret = Make(
        @"(?<![A-Za-z0-9_])((?:Basic|Token)\s+)(?:(?=[A-Za-z0-9._~+/=-]*[0-9._~+/=-])[A-Za-z0-9._~+/=-]{8,}|(?-i:(?=[A-Za-z]*[A-Z])(?=[A-Za-z]*[a-z])[A-Za-z]{10,}))",
        RegexOptions.IgnoreCase);

    // 4. JWT (including URL-safe - and _)
    private static readonly Regex JwtPattern = Make(
        @"(?<![A-Za-z0-9_])eyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*");

    // 5. Well-known API key / token prefixes
    private static readonly Regex KnownSecretPrefix = Make(
        @"(?<![A-Za-z0-9_])(?:sk-ant-|sk-proj-|sk-live-|sk-|pk_live_|rk_live_|AIza|xai-|ghp_|gho_|ghu_|ghs_|ghr_|github_pat_|glpat-|xox[baprs]-|AKIA|hf_|npm_|ARK_)[A-Za-z0-9._~+/-]{6,}");

    // 6. KEY=VALUE env vars, quoted JSON key:value, and YAML/HTTP header key:value secrets
    private static readonly Regex EnvVarSecret = Make(
        @"(?<![A-Za-z0-9_-])([A-Za-z][A-Za-z0-9_-]{0,63}(?:API[_-]?KEY|ACCESS[_-]?KEY|SECRET[_-]?KEY|PRIVATE[_-]?KEY|AUTH[_-]?TOKEN|ACCESS[_-]?TOKEN|REFRESH[_-]?TOKEN|CLIENT[_-]?SECRET|TOKEN|SECRET|PASSWORD|PASSWD|PWD|CREDENTIAL|[_-]KEY)|(?:API[_-]?KEY|SECRET|TOKEN|PASSWORD|PASSWD|PWD|KEY))(\s*=\s*[""']?)(?!\[redacted\])([!-~-[""'`,;&)\]}<>]]{4,})([""']?)",
        RegexOptions.IgnoreCase);

    private static readonly Regex JsonQuotedSecret = Make(
        @"([""'](?:[A-Za-z][A-Za-z0-9_-]{0,63}(?:API[_-]?KEY|ACCESS[_-]?KEY|SECRET[_-]?KEY|PRIVATE[_-]?KEY|AUTH[_-]?TOKEN|ACCESS[_-]?TOKEN|REFRESH[_-]?TOKEN|CLIENT[_-]?SECRET|TOKEN|SECRET|PASSWORD|PASSWD|PWD|CREDENTIAL|[_-]?KEY)|API[_-]?KEY|APIKEY|SECRET|TOKEN|PASSWORD|PASSWD|PWD|CREDENTIAL|KEY)[""'])(\s*:\s*[""']?)(?!\[redacted\])([!-~-[""'`,;&)\]}<>]]{4,})([""']?)",
        RegexOptions.IgnoreCase);

    private static readonly Regex HeaderYamlColonSecret = Make(
        @"(?<![A-Za-z0-9_-])([A-Za-z][A-Za-z0-9_-]{0,63}(?:API[_-]?KEY|ACCESS[_-]?KEY|SECRET[_-]?KEY|PRIVATE[_-]?KEY|AUTH[_-]?TOKEN|ACCESS[_-]?TOKEN|REFRESH[_-]?TOKEN|CLIENT[_-]?SECRET|SIGNING[_-]?SECRET|WEBHOOK[_-]?SECRET|SESSION[_-]?TOKEN|BEARER[_-]?TOKEN|[_-]TOKEN|[_-]SECRET|[_-]PASSWORD|[_-]PASSWD|[_-]PWD|[_-]CREDENTIAL|[_-]KEY)|(?:API[_-]?KEY|APIKEY|SECRET|PASSWORD|PASSWD|PWD|CREDENTIAL))(\s*:\s*[""']?)(?!\[redacted\])([!-~-[""'`,;&)\]}<>]]{4,})([""']?)",
        RegexOptions.IgnoreCase);

    // 7. Email addresses (skip passwordless URI userinfo like ssh://git@github.com; bounded RFC 5321 lengths prevent ReDoS)
    private static readonly Regex EmailPattern = Make(
        @"(?<!://)(?<![A-Za-z0-9_])[A-Za-z0-9_][A-Za-z0-9._%+-]{0,127}@[A-Za-z0-9.-]{1,253}\.[A-Za-z]{2,24}(?![A-Za-z0-9_])");

    // 8. Candidate long ASCII tokens (24+ printable ASCII chars; CJK and fullwidth punctuation act as clean boundaries)
    private static readonly Regex LongTokenCandidate = Make(@"[!-~]{24,}");
    private static readonly Regex Base64WithPadding = Make(@"^[A-Za-z0-9+/]{22,}={1,2}$");

    // 9. Markdown noise cleanup
    private static readonly Regex MarkdownImage = Make(@"!\[([^\]]*)\]\([^)\r\n]*\)");
    private static readonly Regex MarkdownLink = Make(@"\[([^\]]+)\]\([^)\r\n]*\)");
    private static readonly Regex CodeFenceLine = Make(@"(?m)^\s*(?:```+|~~~+)[^\r\n]*$");
    private static readonly Regex HeadingPrefix = Make(@"(?m)^\s*#{1,6}\s+");
    private static readonly Regex BlockquotePrefix = Make(@"(?m)^\s*(?:>\s*)+");
    private static readonly Regex ListPrefix = Make(@"(?m)^\s*(?:[-*+]\s+|\d+\.\s+)");
    private static readonly Regex EmphasisMarkers = Make(@"\*\*|__|~~");
    private static readonly Regex ItalicAsterisk = Make(@"(?<!\w)\*([^*\r\n]+)\*(?!\w)");
    private static readonly Regex Whitespace = Make(@"\s+");

    /// Test seam: optional hook invoked inside the fail-closed try block to verify timeout/exception safety.
    internal static Action? TestBeforeRedactHook;

    /// Redacts sensitive secrets, strips Markdown noise, and truncates to <= 280 chars with `…`.
    /// Strictly fail-closed: returns `""` on any timeout or exception.
    public static string Redact(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            TestBeforeRedactHook?.Invoke();
            var text = SafeSlice(raw);

            // Redact BEFORE stripping Markdown or truncating so secrets inside URLs/code/tail tokens never leak.
            text = PrivateKeyBlock.Replace(text, "[redacted]");
            text = UrlUserInfoSecret.Replace(text, "$1[redacted]$3");
            text = UrlSecretParam.Replace(text, "$1[redacted]");
            text = AuthHeaderSecret.Replace(text, "$1[redacted]");
            text = BearerSecret.Replace(text, "$1[redacted]");
            text = BasicOrTokenSecret.Replace(text, "$1[redacted]");
            text = JwtPattern.Replace(text, "[redacted]");
            text = KnownSecretPrefix.Replace(text, "[redacted]");
            text = EnvVarSecret.Replace(text, "$1$2[redacted]$4");
            text = JsonQuotedSecret.Replace(text, "$1$2[redacted]$4");
            text = HeaderYamlColonSecret.Replace(text, "$1$2[redacted]$4");
            text = EmailPattern.Replace(text, "<email>");
            text = LongTokenCandidate.Replace(text, RedactLongToken);

            // Clean Markdown noise.
            text = MarkdownImage.Replace(text, "$1");
            text = MarkdownLink.Replace(text, "$1");
            text = CodeFenceLine.Replace(text, " ");
            text = HeadingPrefix.Replace(text, "");
            text = BlockquotePrefix.Replace(text, "");
            text = ListPrefix.Replace(text, "");
            text = EmphasisMarkers.Replace(text, "");
            text = ItalicAsterisk.Replace(text, "$1");
            text = text.Replace("`", "", StringComparison.Ordinal);

            text = StripControlChars(text);
            text = Whitespace.Replace(text, " ").Trim();
            if (text.Length == 0) return string.Empty;

            return Truncate(text, MaxPreviewLength);
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// Slices oversized input on a safe non-token boundary (whitespace, non-ASCII, or structural delimiter)
    /// so a secret straddling the 16 KB limit is never cut in half before redaction.
    private static string SafeSlice(string raw)
    {
        if (raw.Length <= MaxInputSliceLength) return raw;
        var fwdLimit = Math.Min(raw.Length, MaxInputSliceLength + BoundarySlack);
        for (var i = MaxInputSliceLength; i < fwdLimit; i++)
        {
            if (IsSafeSliceBoundary(raw[i])) return raw[..i];
        }
        if (fwdLimit == raw.Length) return raw;
        // Fallback: back up completely before any contiguous token run so no secret prefix survives.
        var cut = MaxInputSliceLength;
        while (cut > 0 && IsSliceTokenChar(raw[cut - 1])) cut--;
        return raw[..cut];
    }

    private static bool IsSafeSliceBoundary(char c) =>
        char.IsWhiteSpace(c) || c > 0x7F || !IsSliceTokenChar(c);

    private static bool IsSliceTokenChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
            or '_' or '-' or '.' or '~' or '+' or '/' or '=' or ':';

    private static string RedactLongToken(Match match)
    {
        var token = match.Value;
        // Split on structural delimiters that never belong inside a bare token or path
        // (Markdown ** / ~~, JSON quotes/braces, escapes \" / \', sentence !/? etc.).
        var sb = new StringBuilder(token.Length);
        var i = 0;
        var segStart = 0;
        var changed = false;

        void FlushPiece(int end)
        {
            if (end <= segStart) return;
            var piece = token[segStart..end];
            var replaced = RedactOuterPiece(piece);
            if (!ReferenceEquals(replaced, piece)) changed = true;
            sb.Append(replaced);
        }

        while (i < token.Length)
        {
            if (token[i] == '\\' && i + 1 < token.Length && token[i + 1] is '"' or '\'')
            {
                FlushPiece(i);
                sb.Append(token, i, 2);
                i += 2;
                segStart = i;
                continue;
            }
            if (IsOuterDelimiter(token[i]))
            {
                FlushPiece(i);
                sb.Append(token[i]);
                i++;
                segStart = i;
                continue;
            }
            i++;
        }
        FlushPiece(token.Length);
        return changed ? sb.ToString() : token;
    }

    private static bool IsOuterDelimiter(char c) =>
        c is '"' or '\'' or '`' or '*' or '~' or '{' or '}' or '[' or ']' or '(' or ')'
            or '<' or '>' or ',' or ';' or '!' or '?' or '&' or '|';

    private static string RedactOuterPiece(string piece)
    {
        if (piece.Length < 24) return piece;
        if (piece.Contains("[redacted]", StringComparison.Ordinal) || piece.Contains("<email>", StringComparison.Ordinal))
            return piece;

        // URLs: preserve base structure but redact high-entropy/Base64 path segments (e.g. webhook tokens).
        if (piece.Contains("://", StringComparison.Ordinal))
            return RedactUrlPathSecrets(piece);

        // Legitimate Windows file paths (verified segment-by-segment, never blindly exempting raw backslashes).
        if (piece.Contains('\\') && LooksLikeWindowsPath(piece))
            return piece;

        // Further split on ':' (excluding drive letter prefix), non-trailing '=' (preserving Base64 == padding),
        // and escape sequences \n / \r / \t / literal backslashes in non-path blobs.
        var sb = new StringBuilder(piece.Length);
        var i = 0;
        var segStart = 0;
        var changed = false;

        void FlushCandidate(int end)
        {
            if (end <= segStart) return;
            var sub = piece[segStart..end];
            var replaced = RedactLeafCandidate(sub);
            if (!ReferenceEquals(replaced, sub)) changed = true;
            sb.Append(replaced);
        }

        while (i < piece.Length)
        {
            var c = piece[i];
            if (c == '\\')
            {
                FlushCandidate(i);
                if (i + 1 < piece.Length && piece[i + 1] is 'n' or 'r' or 't')
                {
                    sb.Append(piece, i, 2);
                    i += 2;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
                segStart = i;
                continue;
            }
            if (c == ':')
            {
                FlushCandidate(i);
                sb.Append(c);
                i++;
                segStart = i;
                continue;
            }
            if (c == '=' && !IsTrailingBase64Padding(piece, i))
            {
                FlushCandidate(i);
                sb.Append(c);
                i++;
                segStart = i;
                continue;
            }
            i++;
        }
        FlushCandidate(piece.Length);
        return changed ? sb.ToString() : piece;
    }

    /// True when '=' at index `i` is part of 1-2 trailing Base64 padding chars at the end of a candidate
    /// (allowing optional trailing sentence period '.' right after the padding).
    private static bool IsTrailingBase64Padding(string piece, int index)
    {
        var end = piece.Length;
        while (end > index && piece[end - 1] == '.') end--;
        var eqCount = 0;
        for (var j = index; j < end; j++)
        {
            if (piece[j] != '=') return false;
            eqCount++;
        }
        return eqCount is 1 or 2;
    }

    private static string RedactLeafCandidate(string candidate)
    {
        var end = candidate.Length;
        while (end > 0 && candidate[end - 1] == '.') end--;
        if (end < 24) return candidate;

        var core = end == candidate.Length ? candidate : candidate[..end];
        if (core.Contains("[redacted]", StringComparison.Ordinal) || core.Contains("<email>", StringComparison.Ordinal))
            return candidate;

        // 24+ char Base64 padded with '=' or '=='
        if (core.Length >= 24 && Base64WithPadding.IsMatch(core) && HasBase64Mix(core))
            return end == candidate.Length ? "[redacted]" : string.Concat("[redacted]", candidate.AsSpan(end));

        // 40+ char high-entropy token (excluding verified file paths)
        if (core.Length >= 40 && !LooksLikePathOrUrl(core) && IsHighEntropyToken(core))
            return end == candidate.Length ? "[redacted]" : string.Concat("[redacted]", candidate.AsSpan(end));

        return candidate;
    }

    private static string RedactUrlPathSecrets(string url)
    {
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return url;
        var pathStart = url.IndexOf('/', schemeEnd + 3);
        if (pathStart < 0) return url;
        var pathEnd = url.IndexOfAny(new[] { '?', '#' }, pathStart);
        if (pathEnd < 0) pathEnd = url.Length;
        var path = url[pathStart..pathEnd];
        var parts = path.Split('/');
        var changed = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var seg = parts[i];
            if (seg.Length < 24) continue;
            var segEnd = seg.Length;
            while (segEnd > 0 && seg[segEnd - 1] == '.') segEnd--;
            if (segEnd < 24) continue;
            var core = segEnd == seg.Length ? seg : seg[..segEnd];
            var isSecret = (Base64WithPadding.IsMatch(core) && HasBase64Mix(core))
                || (core.Length >= 40 && !HasFileExtension(core) && IsHighEntropyToken(core));
            if (isSecret)
            {
                parts[i] = segEnd == seg.Length ? "[redacted]" : string.Concat("[redacted]", seg.AsSpan(segEnd));
                changed = true;
            }
        }
        if (!changed) return url;
        return string.Concat(url.AsSpan(0, pathStart), string.Join('/', parts), url.AsSpan(pathEnd));
    }

    private static bool LooksLikeWindowsPath(string core)
    {
        if (!core.Contains('\\')) return false;
        if (core.Contains('"') || core.Contains('\'') || core.Contains('+') || core.Contains('=')) return false;
        var body = core;
        var hasDrive = core.Length >= 3
            && core[0] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
            && core[1] == ':'
            && core[2] == '\\';
        if (hasDrive) body = core[3..];
        else if (core.Contains(':')) return false;

        var segments = body.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        foreach (var seg in segments)
        {
            if (seg.Length >= 40 && !HasFileExtension(seg) && IsHighEntropyToken(seg)) return false;
            if (!IsPlausiblePathSegment(seg)) return false;
        }
        if (HasFileExtension(segments[^1])) return true;
        var simple = 0;
        foreach (var seg in segments)
        {
            if (IsSimpleLowerSegment(seg)) simple++;
        }
        return (hasDrive && segments.Length >= 1) || simple >= 2;
    }

    private static bool HasBase64Mix(string value)
    {
        var hasUpper = false;
        var hasLower = false;
        var hasDigitOrSym = false;
        foreach (var c in value)
        {
            if (c is >= 'A' and <= 'Z') hasUpper = true;
            else if (c is >= 'a' and <= 'z') hasLower = true;
            else if (c is (>= '0' and <= '9') or '+' or '/') hasDigitOrSym = true;
        }
        var classes = (hasUpper ? 1 : 0) + (hasLower ? 1 : 0) + (hasDigitOrSym ? 1 : 0);
        return classes >= 2;
    }

    private static bool LooksLikePathOrUrl(string core)
    {
        if (core.Contains("://", StringComparison.Ordinal)) return true;
        if (core.Contains('\\')) return LooksLikeWindowsPath(core);
        if (core.Contains('+') || core.Contains('=')) return false;
        var slashes = 0;
        foreach (var c in core)
        {
            if (c == '/') slashes++;
        }
        if (slashes == 0) return false;

        var segments = core.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;

        // Relative or POSIX path ending with a recognizable file extension (e.g. a/b/File.cs).
        if (HasFileExtension(segments[^1]) && segments.All(IsPlausiblePathSegment)) return true;

        // Extensionless POSIX/relative paths require >= 2 slashes and human-readable path segments
        // so 40+ unpadded Base64 secrets containing '/' (e.g. AWS Secret Access Keys) are never skipped.
        if (slashes >= 2)
        {
            var simpleSegments = 0;
            foreach (var seg in segments)
            {
                if (!IsPlausiblePathSegment(seg)) return false;
                if (IsSimpleLowerSegment(seg)) simpleSegments++;
            }
            if (simpleSegments >= 2 || (core.StartsWith('/') && simpleSegments >= 1))
                return true;
        }
        return false;
    }

    private static bool HasFileExtension(string segment)
    {
        var dot = segment.LastIndexOf('.');
        if (dot <= 0 || dot >= segment.Length - 1) return false;
        var extLen = segment.Length - dot - 1;
        if (extLen is < 1 or > 8) return false;
        var first = segment[dot + 1];
        if (first is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))) return false;
        for (var i = dot + 2; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9'))) return false;
        }
        return true;
    }

    private static bool IsPlausiblePathSegment(string seg)
    {
        if (seg is "." or ".." or "~") return true;
        if (seg.Length >= 40 && !HasFileExtension(seg) && IsHighEntropyToken(seg)) return false;
        var hasUpper = false;
        var hasLower = false;
        var hasDigit = false;
        var lowerToUpper = 0;
        for (var i = 0; i < seg.Length; i++)
        {
            var c = seg[i];
            if (c is >= 'A' and <= 'Z')
            {
                hasUpper = true;
                if (i > 0 && seg[i - 1] is >= 'a' and <= 'z') lowerToUpper++;
            }
            else if (c is >= 'a' and <= 'z') hasLower = true;
            else if (c is >= '0' and <= '9') hasDigit = true;
        }
        // Reject random high-entropy segments mixing upper, lower, and digits in a long chunk.
        if (seg.Length >= 10 && hasUpper && hasLower && hasDigit) return false;
        if (seg.Length >= 12 && lowerToUpper >= 3 && !seg.Contains('.')) return false;
        return true;
    }

    private static bool IsSimpleLowerSegment(string seg)
    {
        var hasLower = false;
        foreach (var c in seg)
        {
            if (c is >= 'a' and <= 'z') hasLower = true;
            else if (c is not ((>= '0' and <= '9') or '-' or '_' or '.')) return false;
        }
        return hasLower;
    }

    private static bool IsHighEntropyToken(string core)
    {
        // Reject tokens containing non-ASCII characters (normal CJK sentences without spaces).
        var hasUpper = false;
        var hasLower = false;
        var hasDigit = false;
        var hyphens = 0;
        Span<int> freq = stackalloc int[128];
        foreach (var c in core)
        {
            if (c >= 128) return false;
            if (!IsTokenChar(c)) return false;
            freq[c]++;
            if (c is >= 'A' and <= 'Z') hasUpper = true;
            else if (c is >= 'a' and <= 'z') hasLower = true;
            else if (c is >= '0' and <= '9') hasDigit = true;
            else if (c == '-') hyphens++;
        }
        // Pure lowercase hyphenated identifiers (kebab-case branch/doc names) are not secrets.
        if (!hasDigit && !hasUpper && hyphens >= 3) return false;
        var classes = (hasUpper ? 1 : 0) + (hasLower ? 1 : 0) + (hasDigit ? 1 : 0);
        if (classes < 2) return false;

        double entropy = 0;
        double len = core.Length;
        for (var i = 0; i < 128; i++)
        {
            if (freq[i] == 0) continue;
            var p = freq[i] / len;
            entropy -= p * Math.Log2(p);
        }
        return entropy >= 3.3;
    }

    private static bool IsTokenChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' or '+' or '/' or '=' or '.';

    private static string StripControlChars(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var c in input)
        {
            if (c == '\r' || c == '\n' || c == '\t') sb.Append(' ');
            else if (c >= 0x20 && c != 0x7F) sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        var cut = maxLength - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }
}

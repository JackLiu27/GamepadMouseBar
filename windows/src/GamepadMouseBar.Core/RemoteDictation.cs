using System.Text;

namespace GamepadMouseBar.Core;

/// <summary>
/// Mac speech relay (Edge Relay type_text): text recognized on the Mac is typed at the PC caret with
/// SendInput KEYEVENTF_UNICODE, one key-down / key-up pair per UTF-16 code unit (wVk = 0,
/// wScan = code unit). No clipboard, no keyboard layout / IME involved, so CJK, punctuation and
/// surrogate pairs (emoji) arrive exactly as recognized.
/// </summary>
public static class UnicodeTextInput
{
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;

    /// <summary>
    /// Dictation results normally have no control characters. Typing one could act as a key
    /// (Enter sends a chat message, Tab moves focus), so: '\r' is dropped, '\n' and '\t' become one
    /// space (collapsed with a neighbouring space), every other C0 / C1 control character, DEL and
    /// unpaired surrogates are dropped. Everything else is kept verbatim.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c).Append(text[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(c)) continue;
            if (c == '\n' || c == '\t')
            {
                bool prevSpace = sb.Length > 0 && sb[^1] == ' ';
                bool nextSpace = i + 1 < text.Length && text[i + 1] == ' ';
                if (!prevSpace && !nextSpace) sb.Append(' ');
                continue;
            }
            if (c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F)) continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Key-down + key-up KEYEVENTF_UNICODE records for every UTF-16 code unit of <paramref name="text"/> (already sanitized).</summary>
    public static InputRecord[] BuildRecords(string text)
    {
        var records = new InputRecord[text.Length * 2];
        for (int i = 0; i < text.Length; i++)
        {
            ushort unit = text[i];
            records[2 * i] = InputRecord.Key(0, unit, KEYEVENTF_UNICODE);
            records[2 * i + 1] = InputRecord.Key(0, unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
        }
        return records;
    }

    /// <summary>
    /// Splits <paramref name="records"/> (from <see cref="BuildRecords"/>) into consecutive batches of at
    /// most <paramref name="maxBatch"/> records for the input service pipe (MaxBatch = 64). A batch
    /// never ends inside a character: both code units of a surrogate pair (4 records) stay together.
    /// </summary>
    public static List<ArraySegment<InputRecord>> Batches(InputRecord[] records, int maxBatch = InputServiceProtocol.MaxBatch)
    {
        if (maxBatch < 4) throw new ArgumentOutOfRangeException(nameof(maxBatch), "a batch must hold one surrogate pair");
        var result = new List<ArraySegment<InputRecord>>();
        int start = 0;
        while (start < records.Length)
        {
            int end = start;
            while (end < records.Length)
            {
                int unitLen = 2;
                if (end + 3 < records.Length && char.IsHighSurrogate((char)records[end].Scan) && char.IsLowSurrogate((char)records[end + 2].Scan))
                    unitLen = 4;
                if (end - start + unitLen > maxBatch) break;
                end += unitLen;
            }
            if (end == start) end = Math.Min(records.Length, start + maxBatch);
            result.Add(new ArraySegment<InputRecord>(records, start, end - start));
            start = end;
        }
        return result;
    }
}

/// <summary>What the Dynamic Island HUD shows for one voice_status packet.</summary>
public enum VoiceHudStyle { Listening, Processing, Done, Error }

/// <param name="Caption">Live transcript shown as a two-line caption instead of <paramref name="Title"/>
/// (voice_status partial, and processing while a transcript is shown); null = the classic pill.</param>
public readonly record struct VoiceHudSpec(VoiceHudStyle Style, string Title, int HoldMs, bool Persistent, string? Caption = null);

/// <summary>Maps the Mac speech relay's voice_status to the PC HUD pill (ToastForm.ShowVoiceStatus).</summary>
public static class VoiceRelayHud
{
    /// <summary>The listening pill stays up this long after the last update (the Mac may vanish
    /// mid-session). Sessions last up to 10 minutes: the Mac renews the pill with a listening
    /// keepalive every EdgeRelaySpec.VoiceKeepaliveIntervalSeconds, so only a vanished Mac lets it expire.</summary>
    public const int ListeningSafetyMs = 35_000;
    public const int ProcessingHoldMs = 1_500;
    /// <summary>processing with a live caption: held up to the Mac's finishing safety (4 s) so the
    /// transcript does not vanish before done arrives (done replaces it at once).</summary>
    public const int CaptionProcessingHoldMs = 4_000;
    public const int DoneHoldMs = 1_500;
    public const int ErrorHoldMs = 4_000;
    /// <summary>Preview / reason are cut to this many text elements on the pill.</summary>
    public const int MaxShownChars = 24;
    /// <summary>A live caption keeps at most this many text elements (the tail; the HUD shows two lines of it).</summary>
    public const int MaxCaptionElements = 600;

    public const string PartialState = "partial";

    public const string ListeningText = "语音聆听中…";
    public const string ProcessingText = "识别中…";
    public const string DoneText = "已输入";
    public const string ErrorText = "语音输入失败";

    /// <summary>Null for an unknown state (a newer Mac): nothing is shown.</summary>
    public static VoiceHudSpec? Map(string? state, string? preview, string? reason)
    {
        switch (state)
        {
            case "listening":
                return new VoiceHudSpec(VoiceHudStyle.Listening, ListeningText, ListeningSafetyMs, true);
            case PartialState:
            {
                string live = LiveText(preview);
                if (live.Length == 0) return null;
                return new VoiceHudSpec(VoiceHudStyle.Listening, ListeningText, ListeningSafetyMs, true, live);
            }
            case "processing":
                return new VoiceHudSpec(VoiceHudStyle.Processing, ProcessingText, ProcessingHoldMs, false);
            case "done":
            {
                string p = Shorten(preview);
                return new VoiceHudSpec(VoiceHudStyle.Done, p.Length > 0 ? DoneText + "：" + p : DoneText, DoneHoldMs, false);
            }
            case "error":
            {
                string r = Shorten(reason);
                return new VoiceHudSpec(VoiceHudStyle.Error, r.Length > 0 ? r : ErrorText, ErrorHoldMs, false);
            }
            default:
                return null;
        }
    }

    /// <summary>Single line, control characters removed, at most <see cref="MaxShownChars"/> text elements (+ "…").</summary>
    public static string Shorten(string? s)
    {
        string clean = UnicodeTextInput.Sanitize(s).Trim();
        if (clean.Length == 0) return "";
        var info = new System.Globalization.StringInfo(clean);
        if (info.LengthInTextElements <= MaxShownChars) return clean;
        return info.SubstringByTextElements(0, MaxShownChars) + "…";
    }

    /// <summary>
    /// Live transcript for the caption: single line (control characters removed, newlines / tabs as
    /// one space), trimmed, at most <see cref="MaxCaptionElements"/> text elements: the TAIL is kept
    /// ("…" + the latest words), cut on a text-element (grapheme) boundary.
    /// </summary>
    public static string LiveText(string? s)
    {
        string clean = UnicodeTextInput.Sanitize(s).Trim();
        if (clean.Length == 0) return "";
        var info = new System.Globalization.StringInfo(clean);
        int n = info.LengthInTextElements;
        if (n <= MaxCaptionElements) return clean;
        return "…" + info.SubstringByTextElements(n - (MaxCaptionElements - 1)).TrimStart();
    }
}

/// <summary>
/// Session bookkeeping for the live caption (one per PC, fed every voice_status in arrival order).
/// UDP may lose or (in theory) reorder packets; the receiver's replay window already drops anything
/// older than the last accepted seq, and this adds the session rules on top:
///   - a partial never shows after processing / done / error of its session (no text reappearing
///     after the final text was typed);
///   - a packet of an OLDER session (smaller `session`) is ignored;
///   - a packet of a NEWER session starts it (clearing the old caption), even if its listening
///     packet was lost; a new Mac process (other sender id) starts over as well;
///   - a Mac without `session` (older build) behaves exactly as before: each listening is a new
///     session and it never sends partials.
/// Returns what the HUD should show, or null (ignore the packet, keep the HUD as it is).
/// </summary>
public sealed class VoicePreviewTracker
{
    enum Phase { Idle, Listening, Processing, Ended }

    string? _sender;
    int? _session;
    Phase _phase = Phase.Idle;
    string _caption = "";

    public string Caption => _caption;
    public int? Session => _session;
    public bool Listening => _phase == Phase.Listening;

    static bool IsKnown(string? state) =>
        state is "listening" or VoiceRelayHud.PartialState or "processing" or "done" or "error";

    public VoiceHudSpec? OnStatus(string? sender, string? state, int? session, string? preview, string? reason)
    {
        if (!IsKnown(state)) return null;
        if (!string.Equals(sender, _sender, StringComparison.Ordinal))
        {
            _sender = sender;
            _session = null;
            Begin();
        }
        if (session is int s)
        {
            if (_session is int cur && s < cur) return null;   // late packet of an older session
            if (_session != s)
            {
                _session = s;
                Begin();
            }
        }

        switch (state)
        {
            case "listening":
                // The Mac re-sends listening as a HUD keepalive while the session runs. One that
                // arrives after this session's processing / done / error is stale: never bring the
                // listening pill back over the final text.
                if (session != null && _phase is Phase.Processing or Phase.Ended) return null;
                // Old Mac (no session): every listening is a new session. Same session: keep the caption.
                if (session == null || _phase != Phase.Listening) Begin();
                _phase = Phase.Listening;
                return _caption.Length > 0 ? CaptionSpec() : VoiceRelayHud.Map(state, preview, reason);

            case VoiceRelayHud.PartialState:
            {
                if (_phase is Phase.Processing or Phase.Ended) return null;   // never after the finish
                if (session == null && _phase != Phase.Listening) return null;
                string live = VoiceRelayHud.LiveText(preview);
                if (live.Length == 0) return null;
                _phase = Phase.Listening;
                _caption = live;
                return CaptionSpec();
            }

            case "processing":
                if (_phase == Phase.Ended && session != null) return null;   // this session already ended
                _phase = Phase.Processing;
                return _caption.Length > 0
                    ? new VoiceHudSpec(VoiceHudStyle.Processing, VoiceRelayHud.ProcessingText, VoiceRelayHud.CaptionProcessingHoldMs, false, _caption)
                    : VoiceRelayHud.Map(state, preview, reason);

            default: // done / error
                if (_phase == Phase.Ended && session != null) return null;   // duplicate end of this session
                _phase = Phase.Ended;
                _caption = "";
                return VoiceRelayHud.Map(state, preview, reason);
        }
    }

    void Begin()
    {
        _phase = Phase.Idle;
        _caption = "";
    }

    VoiceHudSpec CaptionSpec() =>
        new(VoiceHudStyle.Listening, VoiceRelayHud.ListeningText, VoiceRelayHud.ListeningSafetyMs, true, _caption);
}

/// <summary>
/// Line breaking for the live caption (pure; the HUD passes a GDI+ measure). Greedy from the START
/// of the text, so appended words never re-flow earlier lines (no jitter while speaking):
///   - CJK breaks between any two characters; Latin words break at spaces (an over-long word is
///     split where it overflows);
///   - closing punctuation (，。、！？ . , ! ? ) 」 …) never starts a line: it hangs at the end of the
///     previous one (standard CJK line breaking, kinsoku);
///   - spaces at a break are dropped.
/// </summary>
public static class CaptionLayout
{
    public static List<string> Wrap(string text, double maxWidth, Func<string, double> measure)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text)) return lines;
        var elems = new List<string>();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext()) elems.Add(e.GetTextElement());

        var cur = new List<string>();
        var curW = new List<double>();
        double width = 0;

        void Flush()
        {
            string line = string.Concat(cur).TrimEnd();
            if (line.Length > 0) lines.Add(line);
            cur.Clear();
            curW.Clear();
            width = 0;
        }

        int i = 0;
        while (i < elems.Count)
        {
            string el = elems[i];
            bool space = IsSpace(el);
            if (cur.Count == 0 && space) { i++; continue; }
            double w = Math.Max(0, measure(el));
            if (cur.Count == 0 || width + w <= maxWidth)
            {
                cur.Add(el); curW.Add(w); width += w;
                i++;
                continue;
            }
            // el does not fit on this line.
            if (space) { Flush(); i++; continue; }
            if (IsNoLineStart(el))
            {
                cur.Add(el); curW.Add(w); width += w;   // hanging punctuation
                Flush();
                i++;
                continue;
            }
            int lastSpace = cur.FindLastIndex(IsSpace);
            if (!IsCjk(el) && lastSpace > 0 && !cur.Skip(lastSpace + 1).Any(IsCjk))
            {
                // Move the partial Latin word to the next line.
                var carry = cur.Skip(lastSpace + 1).ToList();
                var carryW = curW.Skip(lastSpace + 1).ToList();
                cur.RemoveRange(lastSpace, cur.Count - lastSpace);
                curW.RemoveRange(lastSpace, curW.Count - lastSpace);
                Flush();
                cur.AddRange(carry);
                curW.AddRange(carryW);
                width = carryW.Sum();
                continue;   // re-try el on the new line
            }
            Flush();
        }
        if (cur.Count > 0) Flush();
        return lines;
    }

    /// <summary>The last <paramref name="maxLines"/> lines and how many earlier lines are hidden.</summary>
    public static (List<string> Lines, int Hidden) Tail(IReadOnlyList<string> lines, int maxLines)
    {
        int n = Math.Max(1, maxLines);
        if (lines.Count <= n) return (lines.ToList(), 0);
        return (lines.Skip(lines.Count - n).ToList(), lines.Count - n);
    }

    static bool IsSpace(string el) => el.Length > 0 && char.IsWhiteSpace(el[0]);

    public static bool IsCjk(string el)
    {
        if (el.Length == 0) return false;
        int cp = el.Length >= 2 && char.IsSurrogatePair(el[0], el[1]) ? char.ConvertToUtf32(el[0], el[1]) : el[0];
        return cp is >= 0x2E80 and <= 0x9FFF      // CJK radicals, kana, CJK unified
            or >= 0xAC00 and <= 0xD7AF            // Hangul
            or >= 0xF900 and <= 0xFAFF            // CJK compatibility
            or >= 0xFF00 and <= 0xFFEF            // full-width forms
            or >= 0x20000 and <= 0x3FFFF;         // CJK extensions
    }

    const string NoLineStartChars = "，。、！？；：）》」』】〕〉”’…·,.!?;:)]}%";

    public static bool IsNoLineStart(string el) => el.Length == 1 && NoLineStartChars.IndexOf(el[0]) >= 0;
}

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

public readonly record struct VoiceHudSpec(VoiceHudStyle Style, string Title, int HoldMs, bool Persistent);

/// <summary>Maps the Mac speech relay's voice_status to the PC HUD pill (ToastForm.ShowVoiceStatus).</summary>
public static class VoiceRelayHud
{
    /// <summary>The listening pill stays up this long at most (the Mac may vanish mid-session).</summary>
    public const int ListeningSafetyMs = 35_000;
    public const int ProcessingHoldMs = 1_500;
    public const int DoneHoldMs = 1_500;
    public const int ErrorHoldMs = 4_000;
    /// <summary>Preview / reason are cut to this many text elements on the pill.</summary>
    public const int MaxShownChars = 24;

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
}

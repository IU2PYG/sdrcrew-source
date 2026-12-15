using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services.Whisper.Native
{
    /// <summary>
    /// Whisper's byte-level BPE tokenizer (the GPT-2 scheme): <c>vocab.json</c> (piece -> id), <c>merges.txt</c> (merge ranks) and <c>added_tokens.json</c> (the special tokens:
    /// end of text, start of transcript, languages, tasks, timestamps).
    /// </summary>
    public sealed class WhisperTokenizer
    {
        private readonly Dictionary<string, int> _vocab = new(); private readonly string[] _pieces;
        private readonly Dictionary<(string, string), int> _rank = new();
        private readonly Dictionary<int, byte> _byteOf = new(); private readonly char[] _charOf = new char[256];
        private readonly Dictionary<string, int> _special = new();
        private static readonly Regex Pre = new(@"'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+", RegexOptions.Compiled);
        private readonly Dictionary<string, int[]> _cache = new();

        public int EndOfText { get; }
        public int StartOfTranscript => Special("<|startoftranscript|>");
        public int Transcribe => Special("<|transcribe|>");
        public int Translate => Special("<|translate|>");
        public int NoTimestamps => Special("<|notimestamps|>");
        public int StartOfPrev => Special("<|startofprev|>");
        public int NoSpeech => _special.TryGetValue("<|nospeech|>", out var n) ? n : Special("<|nocaptions|>");
        /// <summary>First id that is not a plain text piece (the end of text token): every id from here on is a control token.</summary>
        public int FirstControl => EndOfText;
        public int Special(string name) => _special.TryGetValue(name, out var v) ? v : throw new InvalidDataException("token mancante: " + name);
        public int Language(string code) => _special.TryGetValue("<|" + code + "|>", out var v) ? v : -1;
        /// <summary>The language tokens (code -> id), in id order.</summary>
        public IReadOnlyList<(string Code, int Id)> Languages { get; }

        public WhisperTokenizer(string folder)
        {
            var v = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(Path.Combine(folder, "vocab.json")))!;
            var a = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(Path.Combine(folder, "added_tokens.json")))!;
            foreach (var kv in v) _vocab[kv.Key] = kv.Value;
            foreach (var kv in a) _special[kv.Key] = kv.Value;
            if (v.TryGetValue("<|endoftext|>", out var eotId)) _special["<|endoftext|>"] = eotId;
            _pieces = new string[Math.Max(v.Values.Max(), a.Values.Max()) + 1];
            foreach (var kv in v) _pieces[kv.Value] = kv.Key;
            foreach (var kv in a) _pieces[kv.Value] = kv.Key;
            EndOfText = Special("<|endoftext|>");
            var r = 0;
            foreach (var line in File.ReadLines(Path.Combine(folder, "merges.txt")))
            {
                if (line.StartsWith("#version") || line.Length == 0) continue;
                var sp = line.Split(' '); if (sp.Length == 2) _rank[(sp[0], sp[1])] = r++;
            }
            // GPT-2 byte <-> character map: printable bytes stand for themselves, the others are moved above 255
            var bs = new List<int>(); for (var i = '!'; i <= '~'; i++) bs.Add(i); for (var i = 0xA1; i <= 0xAC; i++) bs.Add(i); for (var i = 0xAE; i <= 0xFF; i++) bs.Add(i);
            var cs = new List<int>(bs); var n = 0;
            for (var b = 0; b < 256; b++) if (!bs.Contains(b)) { bs.Add(b); cs.Add(256 + n); n++; }
            for (var i = 0; i < bs.Count; i++) { _byteOf[cs[i]] = (byte)bs[i]; _charOf[bs[i]] = (char)cs[i]; }
            Languages = _special.Where(k => Regex.IsMatch(k.Key, @"^<\|[a-z]{2,3}\|>$") && k.Value > EndOfText && k.Value < Transcribe && k.Key != "<|nospeech|>").OrderBy(k => k.Value).Select(k => (k.Key[2..^2], k.Value)).ToList();
        }

        /// <summary>The text of the plain tokens in <paramref name="ids"/> (control tokens are skipped).</summary>
        public string Decode(IEnumerable<int> ids)
        {
            var bytes = new List<byte>();
            foreach (var id in ids)
            {
                if (id < 0 || id >= EndOfText || id >= _pieces.Length || _pieces[id] == null) continue;
                foreach (var ch in _pieces[id]) if (_byteOf.TryGetValue(ch, out var b)) bytes.Add(b);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        /// <summary>The ids of a piece of text (used for the prompt: words to expect).</summary>
        public int[] Encode(string text)
        {
            var o = new List<int>();
            foreach (Match m in Pre.Matches(text))
            {
                if (_cache.TryGetValue(m.Value, out var c)) { o.AddRange(c); continue; }
                var sb = new StringBuilder(); foreach (var b in Encoding.UTF8.GetBytes(m.Value)) sb.Append(_charOf[b]);
                var ids = Bpe(sb.ToString()); _cache[m.Value] = ids; o.AddRange(ids);
            }
            return o.ToArray();
        }

        private int[] Bpe(string word)
        {
            var parts = word.Select(ch => ch.ToString()).ToList();
            while (parts.Count > 1)
            {
                var best = int.MaxValue; var at = -1;
                for (var i = 0; i < parts.Count - 1; i++) if (_rank.TryGetValue((parts[i], parts[i + 1]), out var rk) && rk < best) { best = rk; at = i; }
                if (at < 0) break;
                parts[at] += parts[at + 1]; parts.RemoveAt(at + 1);
            }
            return parts.Where(p => _vocab.ContainsKey(p)).Select(p => _vocab[p]).ToArray();
        }
    }
}

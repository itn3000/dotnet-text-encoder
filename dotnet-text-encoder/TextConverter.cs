using System;
using System.Text;
using System.IO;
using System.Buffers;
using System.Threading.Tasks;

namespace dotnet_text_encoder
{
    static class TextConverter
    {
        public static Encoding GetEncodingFromString(string? str)
        {
            if (string.IsNullOrEmpty(str))
            {
                return Encoding.UTF8;
            }
            else if (int.TryParse(str, out var cp))
            {
                return Encoding.GetEncoding(cp);
            }
            else
            {
                return Encoding.GetEncoding(str);
            }
        }
        static readonly byte[] Cr = new byte[] { CrValue };
        static readonly byte[] Lf = new byte[] { LfValue };
        static readonly byte[] CrLf = new byte[] { CrValue, LfValue };
        const byte CrValue = 0x0d;
        const byte LfValue = 0x0a;
        public static void ConvertStream(Stream input, Encoding inputEncoding, Stream output, Encoding outputEncoding, bool noPreamble, Newline nl = Newline.None)
        {
            using (var sr = new StreamReader(input, inputEncoding))
            {
                var buf = ArrayPool<char>.Shared.Rent(4096);
                bool first = true;
                var wbuf = ArrayPool<byte>.Shared.Rent(4096);
                bool prevcr = false;
                try
                {
                    while (true)
                    {
                        var charread = sr.Read(buf, 0, buf.Length);
                        if (charread == 0)
                        {
                            break;
                        }
                        if (first && !noPreamble)
                        {
                            var pre = outputEncoding.GetPreamble();
                            if (pre != null && pre.Length != 0)
                            {
                                output.Write(pre, 0, pre.Length);
                            }
                        }
                        first = false;
                        prevcr = WriteBytesToStream(output, buf.AsSpan(0, charread), nl, prevcr, outputEncoding, ref wbuf);
                    }
                    if (prevcr)
                    {
                        // treat last cr
                        WriteNewline(output, nl, Cr.AsSpan());
                    }
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(buf);
                    ArrayPool<byte>.Shared.Return(wbuf);
                }
            }
        }
        static bool WriteBytesToStream(Stream output, ReadOnlySpan<char> input, Newline nl, bool prevcr, Encoding outputEncoding, ref byte[] wbuf)
        {
            int off = 0;
            Span<byte> wspan = wbuf.AsSpan();
            for (int i = 0; i < input.Length; i++)
            {
                if (prevcr)
                {
                    if (input[i] == LfValue)
                    {
                        // CRLF has come
                        WriteNewline(output, nl, CrLf.AsSpan());
                        off = i + 1;
                        prevcr = false;
                        continue;
                    }
                    else
                    {
                        // single CR has come
                        WriteNewline(output, nl, Cr.AsSpan());
                        prevcr = false;
                    }
                }
                if (input[i] == CrValue)
                {
                    // CR has come, but cannot decide to CRLF or single CR,
                    var sp = input.Slice(off, i - off);
                    wbuf = EncodeAndWriteStream(sp, output, outputEncoding, wbuf);
                    off = i + 1;
                    prevcr = true;
                }
                else if (input[i] == LfValue)
                {
                    // single LF has come
                    var sp = input.Slice(off, i - off);
                    wbuf = EncodeAndWriteStream(sp, output, outputEncoding, wbuf);
                    WriteNewline(output, nl, Lf.AsSpan());
                    off = i + 1;
                }
            }
            // write remaining buffer
            if (off < input.Length)
            {
                var sp = input.Slice(off);
                wbuf = EncodeAndWriteStream(sp, output, outputEncoding, wbuf);
            }
            return prevcr;
        }
        static byte[] EncodeAndWriteStream(ReadOnlySpan<char> sp, Stream output, Encoding outputEncoding, byte[] wbuf)
        {
            var wlen = outputEncoding.GetByteCount(sp);
            if (wlen > wbuf.Length)
            {
                ArrayPool<byte>.Shared.Return(wbuf);
                wbuf = ArrayPool<byte>.Shared.Rent(wlen);
            }
            var wspan = wbuf.AsSpan();
            var bytes = outputEncoding.GetBytes(sp, wspan);
            if(bytes != wlen)
            {
                throw new Exception($"unexpected encoding byte length({bytes})");
            }
            var tmp = wspan.Slice(0, wlen);
            output.Write(tmp);
            return wbuf;
        }
        static void WriteNewline(Stream stm, Newline nl, ReadOnlySpan<byte> defaultValue)
        {
            switch (nl)
            {
                case Newline.Cr:
                    stm.Write(Cr.AsSpan());
                    break;
                case Newline.Lf:
                    stm.Write(Lf.AsSpan());
                    break;
                case Newline.Crlf:
                    stm.Write(CrLf.AsSpan());
                    break;
                default:
                    stm.Write(defaultValue);
                    break;
            }
        }

        // Match encoded CR/LF units directly. Decoding and re-encoding the rest of the
        // stream could discard a BOM or replace bytes that are invalid in the encoding.
        public static void ReplaceNewlines(Stream input, Stream output, Newline nl, Encoding encoding)
        {
            Span<byte> buffer = stackalloc byte[4096];
            int count = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            encoding = DetectBom(buffer[..count]) ?? encoding;
            var cr = encoding.GetBytes("\r");
            var lf = encoding.GetBytes("\n");
            var replacement = nl switch
            {
                Newline.Cr => cr,
                Newline.Lf => lf,
                Newline.Crlf => encoding.GetBytes("\r\n"),
                _ => throw new ArgumentOutOfRangeException(nameof(nl))
            };

            // Full buffers keep UTF-16 and UTF-32 code units aligned even on short reads.
            bool previousCr = false;
            while (count > 0)
            {
                int start = 0;
                for (int i = 0; i + cr.Length <= count; i += cr.Length)
                {
                    var unit = buffer.Slice(i, cr.Length);
                    bool isCr = unit.SequenceEqual(cr);
                    bool isLf = unit.SequenceEqual(lf);
                    if (isCr || isLf)
                    {
                        output.Write(buffer[start..i]);
                        // A CR already emitted the replacement, even in the previous buffer.
                        if (!previousCr || !isLf)
                            output.Write(replacement);
                        start = i + cr.Length;
                    }
                    previousCr = isCr;
                }
                output.Write(buffer[start..count]);
                count = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            }
        }

        static Encoding? DetectBom(ReadOnlySpan<byte> prefix)
        {
            // UTF-32 LE starts with the same two bytes as UTF-16 LE.
            var utf32BE = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            foreach (var candidate in new[] { Encoding.UTF32, utf32BE, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF8 })
            {
                if (prefix.StartsWith(candidate.Preamble))
                    return candidate;
            }
            return null;
        }

        public static Newline ParseNewline(string name)
        {
            if(string.IsNullOrEmpty(name))
            {
                return Newline.None;
            }
            switch(name.Trim().ToLowerInvariant())
            {
                case "crlf":
                    return Newline.Crlf;
                case "lf":
                    return Newline.Lf;
                case "cr":
                    return Newline.Cr;
                default:
                    return Newline.None;
            }
        }
    }
}
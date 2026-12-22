using System;
using System.IO;
using System.Security.Cryptography;

namespace Truedat
{
    /// <summary>The audio hash of an Ogg Vorbis or Opus file, taken as the file is read from start to end: the SHA-256 of what
    /// its pages carry, less the second packet of the first stream, which is the comment. Page headers are left out. A tag
    /// editor that makes the comment longer or shorter renumbers every page after it, and may cut the packets into pages
    /// another way; neither changes what the pages carry. Bytes that are not a page are hashed as they are, from where the
    /// pages stop to the end of the file.
    /// <see cref="Finish"/> gives null for a file that is not Ogg, whose first packet is neither a Vorbis nor an Opus
    /// header, or that ends before its comment does.</summary>
    internal sealed class OggPacketHasher : IDisposable
    {
        enum State { Header, Lacing, Payload, Raw }

        readonly SHA256Cng _sha = new SHA256Cng();   // SHA-NI where the processor has it; SHA256.Create() is managed code on this framework
        readonly byte[] _head = new byte[27], _lacing = new byte[255], _magic = new byte[8];
        State _state = State.Header;
        int _headFill, _lacingFill, _segments, _magicFill;
        long _payloadLeft, _payloadAt, _leaveOutFrom, _leaveOutTo;
        bool _anyPage, _onFirstStream;
        uint _firstStream;
        int _packet;   // the packet of the first stream now being read, counted from 0

        internal void Feed(byte[] buffer, int offset, int count)
        {
            int end = offset + count;
            while (offset < end)
            {
                switch (_state)
                {
                    case State.Raw:
                        _sha.TransformBlock(buffer, offset, end - offset, null, 0);
                        return;

                    case State.Header:
                    {
                        int n = Math.Min(27 - _headFill, end - offset);
                        Buffer.BlockCopy(buffer, offset, _head, _headFill, n);
                        _headFill += n; offset += n;
                        if (_headFill < 27) break;
                        if (_head[0] != 'O' || _head[1] != 'g' || _head[2] != 'g' || _head[3] != 'S' || _head[4] != 0)
                        {
                            // Not a page: these bytes and all that follow are hashed as they are.
                            _sha.TransformBlock(_head, 0, 27, null, 0);
                            _headFill = 0;
                            _state = State.Raw;
                            break;
                        }
                        uint stream = BitConverter.ToUInt32(_head, 14);
                        if (!_anyPage) { _anyPage = true; _firstStream = stream; }
                        _onFirstStream = stream == _firstStream;
                        _segments = _head[26];
                        _headFill = 0; _lacingFill = 0;
                        if (_segments > 0) _state = State.Lacing;
                        break;
                    }

                    case State.Lacing:
                    {
                        int n = Math.Min(_segments - _lacingFill, end - offset);
                        Buffer.BlockCopy(buffer, offset, _lacing, _lacingFill, n);
                        _lacingFill += n; offset += n;
                        if (_lacingFill < _segments) break;
                        StartPayload();
                        break;
                    }

                    case State.Payload:
                    {
                        int n = (int)Math.Min(_payloadLeft, end - offset);
                        // The part of these bytes outside the comment: before it, and after it.
                        long from = _payloadAt, to = _payloadAt + n;
                        Take(buffer, offset, from, Math.Min(to, _leaveOutFrom), from);
                        Take(buffer, offset, Math.Max(from, _leaveOutTo), to, from);
                        if (_onFirstStream && _magicFill < 8 && _packet == 0 && _payloadAt < 8)
                            for (long at = _payloadAt; at < to && _magicFill < 8; at++) _magic[_magicFill++] = buffer[offset + (int)(at - from)];
                        _payloadAt += n; _payloadLeft -= n; offset += n;
                        if (_payloadLeft == 0) EndPage();
                        break;
                    }
                }
            }
        }

        void Take(byte[] buffer, int offset, long from, long to, long bufferIsAt)
        {
            if (to > from) _sha.TransformBlock(buffer, offset + (int)(from - bufferIsAt), (int)(to - from), null, 0);
        }

        /// <summary>The page's segment lengths are known: how much it carries, and which part of that is the comment.</summary>
        void StartPayload()
        {
            long at = 0; int packet = _packet;
            _leaveOutFrom = long.MaxValue; _leaveOutTo = long.MaxValue;
            for (int i = 0; i < _segments; i++)
            {
                int length = _lacing[i];
                if (_onFirstStream)
                {
                    if (packet == 1)
                    {
                        if (_leaveOutFrom == long.MaxValue) _leaveOutFrom = at;
                        _leaveOutTo = at + length;
                    }
                    if (length < 255) packet++;   // a segment shorter than 255 ends its packet
                }
                at += length;
            }
            _packetAfterPage = packet;
            _payloadLeft = at; _payloadAt = 0;
            if (at == 0) EndPage(); else _state = State.Payload;
        }

        int _packetAfterPage;

        void EndPage()
        {
            _packet = _packetAfterPage;
            _state = State.Header;
        }

        internal string? Finish()
        {
            if (_state == State.Header && _headFill > 0) _sha.TransformBlock(_head, 0, _headFill, null, 0);   // a few bytes after the last page
            bool vorbis = _magicFill >= 7 && _magic[0] == 1 && _magic[1] == 'v' && _magic[2] == 'o' && _magic[3] == 'r' && _magic[4] == 'b' && _magic[5] == 'i' && _magic[6] == 's';
            bool opus = _magicFill == 8 && _magic[0] == 'O' && _magic[1] == 'p' && _magic[2] == 'u' && _magic[3] == 's' && _magic[4] == 'H' && _magic[5] == 'e' && _magic[6] == 'a' && _magic[7] == 'd';
            if (!_anyPage || !(vorbis || opus) || _packet < 2) return null;
            _sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Program.HexLower(_sha.Hash!);
        }

        public void Dispose() => _sha.Dispose();

        /// <summary>The hash of a whole stream, read in pieces of the given size.</summary>
        internal static string? Of(Stream stream, int piece)
        {
            using var h = new OggPacketHasher();
            var buf = new byte[piece];
            int r;
            while ((r = stream.Read(buf, 0, buf.Length)) > 0) h.Feed(buf, 0, r);
            return h.Finish();
        }
    }
}

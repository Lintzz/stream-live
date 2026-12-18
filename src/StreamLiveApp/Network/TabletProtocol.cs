using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace StreamLiveApp
{
    /// <summary>
    /// Conversa do PC com o app Stream Live Tablet (pasta <c>tablet/</c>), por TCP na rede de casa.
    ///
    /// Cada mensagem é <c>[tipo 1 byte][tamanho 4 bytes, big-endian][conteúdo]</c>. TCP e não o
    /// WebRTC das lives: entre o PC e o tablet não há perda a esconder, e do lado do Android um
    /// socket com MediaCodec é bem menos código que uma pilha WebRTC. O formato é próprio (e não
    /// WebSocket) porque os dois lados são nossos e o Java do tablet não tem biblioteca nenhuma.
    ///
    /// Tablet → PC: <see cref="Hello"/> · <see cref="ListRequest"/> · <see cref="Watch"/> (IP do amigo) ·
    /// <see cref="Password"/> · <see cref="Stop"/> · <see cref="Ping"/>.
    /// PC → tablet: <see cref="HelloReply"/> · <see cref="FriendList"/> (JSON) · <see cref="Video"/>
    /// (H.264 Annex B) · <see cref="Audio"/> (PCM 44,1 kHz estéreo 16 bits) · <see cref="Status"/>
    /// (JSON) · <see cref="PasswordNeeded"/> ("0"/"1" = a anterior foi recusada) · <see cref="Ended"/>
    /// (texto) · <see cref="Pong"/>.
    /// </summary>
    internal static class TabletProtocol
    {
        /// <summary>Porta fixa: o tablet procura o PC nela, endereço por endereço da rede de casa.</summary>
        public const int DefaultPort = 49310;

        /// <summary>Conteúdo do Hello nos dois sentidos. Muda se o formato mudar.</summary>
        public const string Version = "SLTB1";

        /// <summary>
        /// Teto de uma mensagem. O maior quadro é um IDR de 1080p (~130 KB medidos com o teto de
        /// 5 Mbps); 4 MB sobra muito e ainda impede que um tamanho corrompido aloque gigabytes.
        /// </summary>
        public const int MaxPayload = 4 * 1024 * 1024;

        public const int HeaderSize = 5;

        public const byte Hello = (byte)'H';
        public const byte ListRequest = (byte)'L';
        public const byte Watch = (byte)'W';
        public const byte Password = (byte)'P';
        public const byte Stop = (byte)'S';
        public const byte Ping = (byte)'K';

        public const byte HelloReply = (byte)'h';
        public const byte FriendList = (byte)'l';
        public const byte Video = (byte)'v';
        public const byte Audio = (byte)'a';
        public const byte Status = (byte)'s';
        public const byte PasswordNeeded = (byte)'p';
        public const byte Ended = (byte)'e';
        public const byte Pong = (byte)'k';

        /// <summary>Monta uma mensagem pronta para o socket.</summary>
        public static byte[] Encode(byte type, ReadOnlySpan<byte> payload)
        {
            if (payload.Length > MaxPayload) throw new ArgumentOutOfRangeException(nameof(payload));
            var frame = new byte[HeaderSize + payload.Length];
            frame[0] = type;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), payload.Length);
            payload.CopyTo(frame.AsSpan(HeaderSize));
            return frame;
        }

        public static byte[] Encode(byte type, string text) =>
            Encode(type, System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty));

        /// <summary>
        /// Lê o cabeçalho. False quando o tamanho é impossível — conexão corrompida ou algo que
        /// não é o tablet, e o certo é derrubar.
        /// </summary>
        public static bool TryParseHeader(ReadOnlySpan<byte> header, out byte type, out int length)
        {
            type = header[0];
            length = BinaryPrimitives.ReadInt32BigEndian(header.Slice(1, 4));
            return length >= 0 && length <= MaxPayload;
        }

        /// <summary>
        /// Quem pode conectar: só a rede de casa (faixas privadas do IPv4) e a própria máquina.
        /// A faixa da Radmin (26.0.0.0/8) fica de fora de propósito: ela também é "rede local"
        /// para o Windows, e sem este corte qualquer um da VPN assistiria às lives dos outros
        /// através do seu PC.
        /// </summary>
        public static bool IsAllowedClient(IPAddress? address)
        {
            if (address == null) return false;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;

            var b = address.GetAddressBytes();
            if (b[0] == 26) return false;
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            return false;
        }

        /// <summary>Mensagem que pode ser jogada fora quando o tablet não está dando conta.</summary>
        public static bool IsDroppable(byte type) => type == Video || type == Audio;
    }
}

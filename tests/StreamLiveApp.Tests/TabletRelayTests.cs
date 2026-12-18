using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using StreamLiveApp;
using StreamLiveApp.Models;
using Xunit;

namespace StreamLiveApp.Tests;

/// <summary>
/// Modo tablet: o formato das mensagens com o app Android, quem pode conectar, por onde o
/// repasse começa e a conversa de verdade por TCP (servidor real em porta livre).
/// </summary>
public class TabletRelayTests
{
    // ───────────────────────────── Formato ─────────────────────────────

    [Fact]
    public void MensagemVaiEVoltaIgual()
    {
        var frame = TabletProtocol.Encode(TabletProtocol.Watch, "26.10.0.11");

        Assert.True(TabletProtocol.TryParseHeader(frame.AsSpan(0, 5), out var type, out var len));
        Assert.Equal(TabletProtocol.Watch, type);
        Assert.Equal("26.10.0.11", Encoding.UTF8.GetString(frame, 5, len));
    }

    [Fact]
    public void TamanhoBigEndianComoOJavaLe()
    {
        // O DataInputStream.readInt do Android é big-endian: little-endian aqui viraria um
        // tamanho de 16 MB no tablet para um quadro de 256 bytes.
        var frame = TabletProtocol.Encode(TabletProtocol.Video, new byte[256]);
        Assert.Equal(new byte[] { (byte)'v', 0, 0, 1, 0 }, frame[..5]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(TabletProtocol.MaxPayload + 1)]
    public void TamanhoImpossivelDerrubaAConexao(int length)
    {
        var header = new byte[5];
        header[0] = TabletProtocol.Video;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), length);

        Assert.False(TabletProtocol.TryParseHeader(header, out _, out _));
    }

    [Fact]
    public void SoVideoEAudioPodemSerDescartados()
    {
        Assert.True(TabletProtocol.IsDroppable(TabletProtocol.Video));
        Assert.True(TabletProtocol.IsDroppable(TabletProtocol.Audio));
        Assert.False(TabletProtocol.IsDroppable(TabletProtocol.Status));
        Assert.False(TabletProtocol.IsDroppable(TabletProtocol.Ended));
        Assert.False(TabletProtocol.IsDroppable(TabletProtocol.PasswordNeeded));
    }

    // ───────────────────────────── Quem pode conectar ─────────────────────────────

    [Theory]
    [InlineData("192.168.15.7", true)]
    [InlineData("10.0.0.20", true)]
    [InlineData("172.16.4.2", true)]
    [InlineData("172.31.255.1", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:192.168.0.5", true)]
    [InlineData("26.10.0.11", false)]   // Radmin: os amigos não assistem pelo seu PC
    [InlineData("::ffff:26.1.2.3", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2804:14c::1", false)]
    public void SoARedeDeCasaConecta(string ip, bool permitido)
    {
        Assert.Equal(permitido, TabletProtocol.IsAllowedClient(IPAddress.Parse(ip)));
    }

    // ───────────────────────────── Onde o repasse começa ─────────────────────────────

    private static byte[] Nals(params int[] types)
    {
        var data = new List<byte>();
        foreach (var t in types) data.AddRange(new byte[] { 0, 0, 0, 1, (byte)(0x60 | t), 0x88, 0x84 });
        return data.ToArray();
    }

    [Fact]
    public void RepasseComecaNoIdrComSps()
    {
        Assert.True(StreamManager.CanRelayStartAt(Nals(7, 8, 5)));
    }

    [Fact]
    public void IdrSemSpsNaoAbreUmDecoderZerado()
    {
        Assert.False(StreamManager.CanRelayStartAt(Nals(5)));
    }

    [Fact]
    public void QuadroComumOuSeiNaoComecamORepasse()
    {
        Assert.False(StreamManager.CanRelayStartAt(Nals(1)));
        Assert.False(StreamManager.CanRelayStartAt(Nals(6, 1)));
    }

    // ───────────────────────────── Lista e estado ─────────────────────────────

    [Fact]
    public void ListaPoeQuemEstaEmLivePrimeiro()
    {
        var friends = new[]
        {
            new Friend { Name = "Carla", Ip = "26.0.0.3" },
            new Friend { Name = "Bruno", Ip = "26.0.0.2", IsOnline = true },
            new Friend { Name = "Ana", Ip = "26.0.0.1", IsOnline = true, IsStreaming = true },
        };

        using var doc = JsonDocument.Parse(TabletRelay.BuildFriendListJson(friends));
        var nomes = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("nome").GetString()).ToList();

        Assert.Equal(new[] { "Ana", "Bruno", "Carla" }, nomes);
        Assert.True(doc.RootElement[0].GetProperty("aoVivo").GetBoolean());
        Assert.False(doc.RootElement[1].GetProperty("aoVivo").GetBoolean());
        Assert.Equal("26.0.0.1", doc.RootElement[0].GetProperty("ip").GetString());
    }

    [Fact]
    public void OfflineComLiveAntigaNaoApareceAoVivo()
    {
        // IsStreaming pode ficar de uma sondagem antiga; sem online, não dá para entrar.
        var friends = new[] { new Friend { Name = "Ana", Ip = "26.0.0.1", IsOnline = false, IsStreaming = true } };
        using var doc = JsonDocument.Parse(TabletRelay.BuildFriendListJson(friends));
        Assert.False(doc.RootElement[0].GetProperty("aoVivo").GetBoolean());
    }

    [Theory]
    [InlineData(ConnectionHealth.Conectando, "conectando")]
    [InlineData(ConnectionHealth.AoVivo, "aovivo")]
    [InlineData(ConnectionHealth.Instavel, "instavel")]
    [InlineData(ConnectionHealth.Reconectando, "reconectando")]
    [InlineData(ConnectionHealth.Perdida, "perdida")]
    [InlineData(ConnectionHealth.Encerrada, "encerrada")]
    public void EstadoNoVocabularioDoTablet(ConnectionHealth health, string esperado)
    {
        using var doc = JsonDocument.Parse(TabletRelay.StatusJson(health, "x"));
        Assert.Equal(esperado, doc.RootElement.GetProperty("estado").GetString());
        Assert.Equal("x", doc.RootElement.GetProperty("texto").GetString());
    }

    // ───────────────────────────── Conversa de verdade ─────────────────────────────

    private static TabletRelay NewRelay(params Friend[] friends) =>
        new(() => friends, action => action(), port: 0, loopbackOnly: true);

    private static async Task<NetworkStream> ConnectAsync(int port, string hello = TabletProtocol.Version)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(TabletProtocol.Encode(TabletProtocol.Hello, hello));
        return stream;
    }

    private static async Task<(byte Type, byte[] Payload)> ReadAsync(NetworkStream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cts.Token);
        Assert.True(TabletProtocol.TryParseHeader(header, out var type, out var len));
        var payload = new byte[len];
        await stream.ReadExactlyAsync(payload, cts.Token);
        return (type, payload);
    }

    [Fact]
    public async Task TabletFazHelloEPedeALista()
    {
        using var relay = NewRelay(new Friend { Name = "Ana", Ip = "26.0.0.1", IsOnline = true, IsStreaming = true });
        await using var stream = await ConnectAsync(relay.Port);

        var reply = await ReadAsync(stream);
        Assert.Equal(TabletProtocol.HelloReply, reply.Type);
        Assert.StartsWith(TabletProtocol.Version + "|", Encoding.UTF8.GetString(reply.Payload));

        await stream.WriteAsync(TabletProtocol.Encode(TabletProtocol.ListRequest, ReadOnlySpan<byte>.Empty));
        var list = await ReadAsync(stream);
        Assert.Equal(TabletProtocol.FriendList, list.Type);
        Assert.Contains("\"Ana\"", Encoding.UTF8.GetString(list.Payload));
    }

    [Fact]
    public async Task PingRecebePong()
    {
        using var relay = NewRelay();
        await using var stream = await ConnectAsync(relay.Port);
        await ReadAsync(stream); // hello

        await stream.WriteAsync(TabletProtocol.Encode(TabletProtocol.Ping, ReadOnlySpan<byte>.Empty));
        Assert.Equal(TabletProtocol.Pong, (await ReadAsync(stream)).Type);
    }

    [Fact]
    public async Task PedidoDeIpForaDaListaNaoConectaEmNada()
    {
        // O PC nunca conecta num endereço só porque alguém na rede de casa pediu.
        using var relay = NewRelay(new Friend { Name = "Ana", Ip = "26.0.0.1" });
        await using var stream = await ConnectAsync(relay.Port);
        await ReadAsync(stream); // hello

        await stream.WriteAsync(TabletProtocol.Encode(TabletProtocol.Watch, "26.9.9.9"));
        var reply = await ReadAsync(stream);
        Assert.Equal(TabletProtocol.Ended, reply.Type);
    }

    [Fact]
    public async Task VersaoDiferenteEDerrubada()
    {
        using var relay = NewRelay();
        await using var stream = await ConnectAsync(relay.Port, hello: "SLTB0");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[5];
        var read = await stream.ReadAsync(buffer, cts.Token);
        Assert.Equal(0, read); // fechada sem resposta
    }

    [Fact]
    public async Task SegundoTabletSubstituiOPrimeiro()
    {
        using var relay = NewRelay();
        await using var primeiro = await ConnectAsync(relay.Port);
        await ReadAsync(primeiro);
        await using var segundo = await ConnectAsync(relay.Port);
        await ReadAsync(segundo);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = await primeiro.ReadAsync(new byte[5], cts.Token);
        Assert.Equal(0, read);
    }
}

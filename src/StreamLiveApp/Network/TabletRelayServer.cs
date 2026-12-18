using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace StreamLiveApp
{
    /// <summary>
    /// Escuta o app do tablet (ver <see cref="TabletProtocol"/>). Um tablet por vez: quem
    /// conecta depois derruba o anterior — é o mesmo tablet reabrindo o app ou voltando de uma
    /// queda do Wi-Fi, e a conexão velha já está morta sem o Windows saber.
    /// </summary>
    internal sealed class TabletRelayServer : IDisposable
    {
        /// <summary>
        /// Quanto pode acumular na fila de um tablet antes de começar a descartar vídeo e áudio.
        /// Uns 2 s de live no teto de 5 Mbps: acima disso o Wi-Fi não está dando conta, e
        /// segurar mais só atrasaria a imagem em relação ao jogo do amigo.
        /// </summary>
        internal const int MaxQueuedBytes = 1_500_000;

        private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(3);

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _clientLock = new();
        private Client? _client;
        private bool _disposed;

        /// <summary>Mensagem do tablet (tipo, conteúdo). Sai na thread de leitura do socket.</summary>
        public event Action<byte, byte[]>? MessageReceived;

        /// <summary>Um tablet completou o Hello.</summary>
        public event Action? ClientConnected;

        /// <summary>O tablet atual caiu ou foi substituído.</summary>
        public event Action? ClientDisconnected;

        public int Port { get; }

        public bool HasClient { get { lock (_clientLock) return _client != null; } }

        /// <param name="loopbackOnly">
        /// Só a própria máquina (o <c>--demo --tablet</c>): o tablet chega pelo cabo com
        /// <c>adb reverse</c>. Escutar em todas as interfaces com um .exe recém-compilado abre o
        /// aviso do firewall do Windows; o loopback não abre.
        /// </param>
        public TabletRelayServer(int port = TabletProtocol.DefaultPort, bool loopbackOnly = false)
        {
            _listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        /// <summary>Manda para o tablet atual, se houver. Vídeo e áudio são descartados com a fila cheia.</summary>
        public void Send(byte type, byte[] payload)
        {
            Client? client;
            lock (_clientLock) client = _client;
            client?.Enqueue(TabletProtocol.Encode(type, payload), TabletProtocol.IsDroppable(type));
        }

        public void Send(byte type, string text) => Send(type, System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty));

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (Exception ex)
                {
                    DiagnosticLog.Warn("Tablet", "falha ao aceitar conexão: " + ex.Message);
                    continue;
                }

                var remote = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (!TabletProtocol.IsAllowedClient(remote))
                {
                    DiagnosticLog.Warn("Tablet", $"conexão recusada de {remote}: fora da rede de casa");
                    try { tcp.Dispose(); } catch { }
                    continue;
                }

                _ = HandleClientAsync(tcp);
            }
        }

        private async Task HandleClientAsync(TcpClient tcp)
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            var header = new byte[TabletProtocol.HeaderSize];

            // Primeiro o Hello, com prazo: a varredura do tablet abre conexão em cada endereço da
            // rede, e outro programa que caísse nesta porta não pode ficar pendurado aqui.
            using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                helloCts.CancelAfter(HelloTimeout);
                try
                {
                    await stream.ReadExactlyAsync(header, helloCts.Token);
                    if (!TabletProtocol.TryParseHeader(header, out var type, out var len) ||
                        type != TabletProtocol.Hello || len > 64)
                        throw new InvalidOperationException("Hello inválido");
                    var hello = new byte[len];
                    await stream.ReadExactlyAsync(hello, helloCts.Token);
                    if (System.Text.Encoding.UTF8.GetString(hello) != TabletProtocol.Version)
                        throw new InvalidOperationException("versão diferente do tablet");
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Info("Tablet", "conexão sem Hello válido: " + ex.Message);
                    try { tcp.Dispose(); } catch { }
                    return;
                }
            }

            var client = new Client(tcp);
            Client? old;
            lock (_clientLock)
            {
                old = _client;
                _client = client;
            }
            if (old != null)
            {
                old.Close();
                ClientDisconnected?.Invoke();
            }

            client.Enqueue(TabletProtocol.Encode(TabletProtocol.HelloReply,
                $"{TabletProtocol.Version}|{Environment.MachineName}"), droppable: false);
            DiagnosticLog.Info("Tablet", $"tablet conectado ({(tcp.Client.RemoteEndPoint as IPEndPoint)?.Address})");
            ClientConnected?.Invoke();

            try
            {
                while (!_cts.IsCancellationRequested && !client.IsClosed)
                {
                    await stream.ReadExactlyAsync(header, _cts.Token);
                    if (!TabletProtocol.TryParseHeader(header, out var type, out var len))
                        break;
                    var payload = len == 0 ? Array.Empty<byte>() : new byte[len];
                    if (len > 0) await stream.ReadExactlyAsync(payload, _cts.Token);

                    if (type == TabletProtocol.Ping)
                    {
                        client.Enqueue(TabletProtocol.Encode(TabletProtocol.Pong, ReadOnlySpan<byte>.Empty), droppable: false);
                        continue;
                    }

                    try { MessageReceived?.Invoke(type, payload); }
                    catch (Exception ex) { DiagnosticLog.Error("Tablet", "falha ao tratar mensagem do tablet", ex); }
                }
            }
            catch (Exception) { /* queda do socket: tratada abaixo */ }

            bool wasCurrent;
            lock (_clientLock)
            {
                wasCurrent = ReferenceEquals(_client, client);
                if (wasCurrent) _client = null;
            }
            client.Close();
            if (wasCurrent)
            {
                DiagnosticLog.Info("Tablet", "tablet desconectado");
                ClientDisconnected?.Invoke();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            Client? client;
            lock (_clientLock) { client = _client; _client = null; }
            client?.Close();
        }

        /// <summary>
        /// Uma conexão com fila própria de envio. Escrever direto do evento de vídeo travaria a
        /// thread de recepção do RTP sempre que o Wi-Fi engasgasse.
        /// </summary>
        private sealed class Client
        {
            private readonly TcpClient _tcp;
            private readonly NetworkStream _stream;
            private readonly Queue<byte[]> _queue = new();
            private readonly SemaphoreSlim _signal = new(0);
            private readonly CancellationTokenSource _cts = new();
            private int _queuedBytes;
            private int _dropped;
            private volatile bool _closed;

            public bool IsClosed => _closed;

            public Client(TcpClient tcp)
            {
                _tcp = tcp;
                _stream = tcp.GetStream();
                _ = WriteLoopAsync();
            }

            public void Enqueue(byte[] frame, bool droppable)
            {
                if (_closed) return;
                lock (_queue)
                {
                    if (droppable && _queuedBytes + frame.Length > MaxQueuedBytes)
                    {
                        if (++_dropped % 100 == 1)
                            DiagnosticLog.Warn("Tablet", $"fila do tablet cheia: {_dropped} mensagens de mídia descartadas");
                        return;
                    }
                    _queue.Enqueue(frame);
                    _queuedBytes += frame.Length;
                }
                _signal.Release();
            }

            private async Task WriteLoopAsync()
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        await _signal.WaitAsync(_cts.Token);
                        byte[] frame;
                        lock (_queue)
                        {
                            if (_queue.Count == 0) continue;
                            frame = _queue.Dequeue();
                            _queuedBytes -= frame.Length;
                        }
                        await _stream.WriteAsync(frame, _cts.Token);
                    }
                }
                catch (Exception) { Close(); }
            }

            public void Close()
            {
                if (_closed) return;
                _closed = true;
                try { _cts.Cancel(); } catch { }
                try { _tcp.Dispose(); } catch { }
            }
        }
    }
}

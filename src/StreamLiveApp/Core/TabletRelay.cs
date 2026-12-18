using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using StreamLiveApp.Models;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.FFmpeg;
using Timer = System.Threading.Timer;

namespace StreamLiveApp
{
    /// <summary>
    /// Modo tablet: o tablet escolhe uma live da lista de amigos e o PC a assiste por ele, só
    /// repassando — o vídeo continua em H.264 e o som em PCM, sem decodificar, desenhar nem
    /// tocar nada aqui (<see cref="ViewerSession.ForTablet"/>). O amigo não muda nada: para
    /// ele, é você assistindo pela Radmin como sempre.
    ///
    /// Existe porque o dono joga na tela principal e quer ver a live dos amigos no tablet sem
    /// pesar o PC. O tablet não entra na Radmin (não existe Radmin para Android), então o PC
    /// faz a ponte; o custo aqui fica sendo só a rede.
    ///
    /// Desligado de fábrica (<c>AppSettings.TabletRelay</c>): abre uma porta na rede de casa, e
    /// quem não usa tablet não tem por que ter isso aberto.
    /// </summary>
    public sealed class TabletRelay : IDisposable
    {
        /// <summary>
        /// Quanto a live continua sendo recebida depois que o tablet cai. Uma queda curta do
        /// Wi-Fi (ou o app reaberto) volta para a mesma sessão sem refazer a conexão com o amigo.
        /// </summary>
        internal static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(15);

        private readonly TabletRelayServer _server;
        private readonly Func<IReadOnlyList<Friend>> _friends;
        private readonly Action<Action> _runOnUi;
        private readonly object _lock = new();

        private ViewerSession? _session;
        private DemoTabletFeed? _demo;
        private Friend? _watching;
        private Timer? _graceTimer;
        private bool _disposed;

        public int Port => _server.Port;

        /// <param name="friends">Lista de amigos atual (lida na thread de UI).</param>
        /// <param name="runOnUi">Executa na thread de UI: a ViewerSession foi feita para viver lá.</param>
        /// <param name="port">Porta; 0 = qualquer livre (só os testes).</param>
        /// <param name="loopbackOnly">Só a própria máquina (ver <see cref="TabletRelayServer"/>).</param>
        public TabletRelay(Func<IReadOnlyList<Friend>> friends, Action<Action> runOnUi,
            int port = TabletProtocol.DefaultPort, bool loopbackOnly = false)
        {
            _friends = friends;
            _runOnUi = runOnUi;
            _server = new TabletRelayServer(port, loopbackOnly);
            _server.MessageReceived += OnMessage;
            _server.ClientConnected += OnTabletConnected;
            _server.ClientDisconnected += OnTabletDisconnected;
        }

        // ───────────────────────────── Mensagens do tablet ─────────────────────────────

        private void OnMessage(byte type, byte[] payload)
        {
            switch (type)
            {
                case TabletProtocol.ListRequest:
                    _runOnUi(SendFriendList);
                    break;
                case TabletProtocol.Watch:
                    var ip = System.Text.Encoding.UTF8.GetString(payload);
                    _runOnUi(() => StartWatching(ip));
                    break;
                case TabletProtocol.Password:
                    var password = System.Text.Encoding.UTF8.GetString(payload);
                    _runOnUi(() => _session?.SubmitPassword(password));
                    break;
                case TabletProtocol.Stop:
                    _runOnUi(StopWatching);
                    break;
            }
        }

        private void OnTabletConnected()
        {
            lock (_lock)
            {
                _graceTimer?.Dispose();
                _graceTimer = null;
            }
        }

        private void OnTabletDisconnected()
        {
            lock (_lock)
            {
                if (_disposed || (_session == null && _demo == null)) return;
                _graceTimer?.Dispose();
                _graceTimer = new Timer(_ =>
                {
                    if (!_server.HasClient) _runOnUi(StopWatching);
                }, null, ReconnectGrace, Timeout.InfiniteTimeSpan);
            }
        }

        private void SendFriendList()
        {
            var json = BuildFriendListJson(_friends());
            _server.Send(TabletProtocol.FriendList, json);
        }

        /// <summary>
        /// JSON da lista para o tablet: em live primeiro, depois online, depois offline. O tablet
        /// só mostra; quem decide quem está em live é a sondagem que o PC já faz.
        /// </summary>
        internal static string BuildFriendListJson(IEnumerable<Friend> friends)
        {
            var items = friends
                .OrderBy(f => f.IsOnline && f.IsStreaming ? 0 : f.IsOnline ? 1 : 2)
                .ThenBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new
                {
                    ip = f.Ip,
                    nome = f.DisplayName,
                    online = f.IsOnline,
                    aoVivo = f.IsOnline && f.IsStreaming,
                });
            return JsonSerializer.Serialize(items);
        }

        /// <summary>Estado da sessão no vocabulário do tablet.</summary>
        internal static string StatusJson(ConnectionHealth health, string text) =>
            JsonSerializer.Serialize(new
            {
                estado = health switch
                {
                    ConnectionHealth.AoVivo => "aovivo",
                    ConnectionHealth.Instavel => "instavel",
                    ConnectionHealth.Reconectando => "reconectando",
                    ConnectionHealth.Perdida => "perdida",
                    ConnectionHealth.Encerrada => "encerrada",
                    _ => "conectando",
                },
                texto = text ?? string.Empty,
            });

        // ───────────────────────────── Sessão ─────────────────────────────

        private void StartWatching(string ip)
        {
            if (_disposed) return;

            // Só amigos da lista: o tablet manda um IP, e o PC nunca vai conectar num endereço
            // qualquer só porque alguém na rede de casa pediu.
            var friend = _friends().FirstOrDefault(f =>
                string.Equals(f.Ip, ip, StringComparison.OrdinalIgnoreCase));
            if (friend == null)
            {
                _server.Send(TabletProtocol.Ended, "Esse amigo não está mais na lista do PC.");
                return;
            }

            // Mesma live (tablet que voltou de uma queda): segue na sessão aberta, só pede um
            // IDR para o decoder novo do tablet ter por onde começar.
            if (ReferenceEquals(friend, _watching) && (_session != null || _demo != null))
            {
                if (_demo != null) _demo.Restart();
                else
                {
                    _session!.RestartTabletVideo();
                    _server.Send(TabletProtocol.Status, StatusJson(_session.Health, _session.StatusText));
                }
                return;
            }

            StopWatching();
            _watching = friend;
            _server.Send(TabletProtocol.Status, StatusJson(ConnectionHealth.Conectando, "Conectando..."));
            DiagnosticLog.Info("Tablet", $"tablet assistindo {friend.DisplayName}");

            if (DemoMode.IsEnabled)
            {
                _demo = new DemoTabletFeed(DemoMode.SceneFor(friend), _server);
                _server.Send(TabletProtocol.Status, StatusJson(ConnectionHealth.AoVivo, string.Empty));
                return;
            }

            var session = new ViewerSession(friend) { ForTablet = true };
            session.TabletVideo += frame => _server.Send(TabletProtocol.Video, frame);
            session.TabletAudio += pcm => _server.Send(TabletProtocol.Audio, pcm);
            session.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName is nameof(ViewerSession.Health) or nameof(ViewerSession.StatusText))
                    _server.Send(TabletProtocol.Status, StatusJson(session.Health, session.StatusText));
            };
            session.PasswordRequested += (s, failed) =>
                _server.Send(TabletProtocol.PasswordNeeded, failed ? "1" : "0");
            session.LiveEnded += (s, notice) =>
            {
                _server.Send(TabletProtocol.Ended, notice);
                if (ReferenceEquals(_session, s)) StopWatching();
            };

            _session = session;
            _ = ConnectAsync(session);
        }

        private async System.Threading.Tasks.Task ConnectAsync(ViewerSession session)
        {
            try
            {
                await session.ConnectAsync();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Tablet", "falha ao conectar na live para o tablet", ex);
                _server.Send(TabletProtocol.Status,
                    StatusJson(ConnectionHealth.Perdida, "Não deu para conectar na live."));
            }
        }

        private void StopWatching()
        {
            lock (_lock)
            {
                _graceTimer?.Dispose();
                _graceTimer = null;
            }

            var session = _session;
            _session = null;
            _demo?.Dispose();
            _demo = null;
            _watching = null;
            if (session != null)
            {
                DiagnosticLog.Info("Tablet", "repasse para o tablet encerrado");
                session.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopWatching();
            _server.Dispose();
        }

        /// <summary>
        /// Live de mentira para o <c>--demo --tablet</c>: a cena desenhada do modo demonstração,
        /// codificada pelo mesmo encoder das lives, e silêncio no áudio. Testa o caminho inteiro do
        /// tablet (achar o PC, lista, vídeo, som) sem Radmin e sem amigo nenhum.
        /// </summary>
        private sealed class DemoTabletFeed : IDisposable
        {
            private const int AudioRate = 44100;
            private const int AudioFrameSamples = AudioRate / 50;

            private readonly DemoFeed _feed;
            private readonly TabletRelayServer _server;
            private readonly FFmpegVideoEncoder _encoder;
            private readonly object _encoderLock = new();
            private readonly Timer _audioTimer;
            private bool _disposed;

            public DemoTabletFeed(DemoScene scene, TabletRelayServer server)
            {
                _server = server;
                StreamManager.EnsureMediaInitialized();
                _encoder = StreamManager.CreateH264Encoder();
                _feed = new DemoFeed(scene, rgb32: true);
                _feed.FrameReady += OnFrame;
                _audioTimer = new Timer(_ => SendTone(), null, 0, 20);
            }

            private void OnFrame(byte[] pixels, int width, int height)
            {
                byte[]? encoded;
                lock (_encoderLock)
                {
                    if (_disposed) return;
                    StreamManager.PrepareEncoder(_encoder, width, height, 30);
                    encoded = _encoder.EncodeVideo(width, height, pixels, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.H264);
                }
                if (encoded != null && encoded.Length > 0) _server.Send(TabletProtocol.Video, encoded);
            }

            /// <summary>
            /// Silêncio no ritmo do áudio de verdade (50 pacotes por segundo): o tablet abre e
            /// alimenta a saída de som do mesmo jeito. Um tom audível ia direto para o fone de quem
            /// testa — que normalmente está jogando com o som do tablet no ouvido.
            /// </summary>
            private void SendTone()
            {
                if (_disposed) return;
                _server.Send(TabletProtocol.Audio, new byte[AudioFrameSamples * 4]);
            }

            public void Restart()
            {
                lock (_encoderLock) StreamManager.ForceIdr(_encoder);
            }

            public void Dispose()
            {
                lock (_encoderLock)
                {
                    if (_disposed) return;
                    _disposed = true;
                }
                _audioTimer.Dispose();
                _feed.Dispose();
                try { _encoder.Dispose(); } catch { }
            }
        }
    }
}

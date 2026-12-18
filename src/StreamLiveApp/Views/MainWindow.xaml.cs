using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StreamLiveApp.Models;
using StreamLiveApp.Services;

namespace StreamLiveApp
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        private SignalingServer? _server;
        private HostBroadcast? _hostBroadcast;
        private WriteableBitmap? _hostBitmap;

        private ObservableCollection<Friend>? _friends;
        private ICollectionView? _friendsView;
        private readonly ObservableCollection<ViewerSession> _sessions = new ObservableCollection<ViewerSession>();
        private ICollectionView? _gridView;
        private ViewerSession? _focusedSession;

        private ViewerSession? _activeSession;
        /// <summary>Live em foco: recebe o volume da barra, o PiP e o destaque na borda.</summary>
        public ViewerSession? ActiveSession
        {
            get => _activeSession;
            private set { if (_activeSession != value) { _activeSession = value; OnPropertyChanged(); } }
        }

        private bool _showStats;
        /// <summary>Liga o contador de fps/latência sobre cada live.</summary>
        public bool ShowStats
        {
            get => _showStats;
            private set { if (_showStats != value) { _showStats = value; OnPropertyChanged(); } }
        }

        private PipWindow? _activePip;
        private string _lastRoomPassword = string.Empty;

        // Escolhas de privacidade da última live, para pré-preencher a próxima. Ficam só em
        // memória, como a senha: nada disso é gravado em disco, então fechar o app zera.
        // Tela da live no ar (ou da última): vem marcada na próxima vez que o modal abre.
        private CaptureSource? _selectedSource;
        private string? _downloadUrl;
        private string? _downloadChecksumUrl;

        private readonly System.Windows.Threading.DispatcherTimer _mouseIdleTimer;
        private System.Windows.Threading.DispatcherTimer? _statusTimer;
        private int _statusRefreshRunning;

        // Evita que sincronizar o estado visual dos toggles dispare os handlers de novo.
        private bool _syncingToggles;

        // Ligada enquanto as preferências salvas são aplicadas aos controles, para a carga
        // não disparar uma regravação do arquivo que acabou de ser lido.
        // Começa travado: o IsChecked="True" do ChkFriendsOnly no XAML dispara o Checked dentro
        // do InitializeComponent, antes do Load, e o PersistSettings regravava o settings.json
        // com os valores de fábrica — apagando, por exemplo, o "não fechar o Radmin" escolhido
        // na última vez. Só destrava depois que o arquivo foi lido (ApplyLoadedSettings).
        private bool _loadingSettings = true;
        private bool _isBroadcasting;
        private WidgetBridge? _widgetBridge;

        /// <summary>Fechamento pedido pelo "Encerrar live" do widget: sem confirmação.</summary>
        private bool _closeRequestedByWidget;
        private string _hostVideoStats = string.Empty;
        private string _hostAudioStats = string.Empty;

        private int _gridColumns = 1;
        /// <summary>Colunas da grade de lives — 1 live ocupa tudo, 2 lado a lado, 3-4 em 2x2, 5+ em 3 colunas.</summary>
        public int GridColumns
        {
            get => _gridColumns;
            private set { if (_gridColumns != value) { _gridColumns = value; OnPropertyChanged(); } }
        }

        public MainWindow()
        {
            InitializeComponent();

            // 1200×760 cabe o modal de transmitir com folga (no 900×550 de antes ele vazava por
            // baixo). Em notebook 1366×768 a altura não cabe: encolhe até a área útil.
            var size = WindowHelper.FitToWorkArea(new System.Windows.Size(Width, Height), SystemParameters.WorkArea);
            Width = size.Width;
            Height = size.Height;
            PlaceOnSecondaryScreenIfAsked();

            DataContext = this;

            // Maximizada, a janela passa da tela pela moldura escondida do WindowChrome.
            StateChanged += (s, ev) => UpdateMaximizedInset();
            DpiChanged += (s, ev) => UpdateMaximizedInset();

            _mouseIdleTimer = new System.Windows.Threading.DispatcherTimer();
            _mouseIdleTimer.Interval = TimeSpan.FromSeconds(2.5);
            _mouseIdleTimer.Tick += MouseIdleTimer_Tick;

            // A prévia do host fica escondida quase sempre; lido da thread de captura.
            HostPreviewCard.IsVisibleChanged += (s, ev) => _hostPreviewVisible = ev.NewValue is true;

            // A barra do player aparece com o mouse. Pelo teclado, o foco chegava em botões
            // invisíveis: ela acende quando um deles recebe foco e fica enquanto o foco estiver lá.
            VideoControlsBar.IsKeyboardFocusWithinChanged += (s, ev) =>
            {
                if (ev.NewValue is true) ShowVideoControls();
                else { _mouseIdleTimer.Stop(); _mouseIdleTimer.Start(); }
            };
            this.MouseMove += MainWindow_MouseMove;
            this.Loaded += MainWindow_Loaded;

            _sessions.CollectionChanged += Sessions_CollectionChanged;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            FriendsService.OnPersistenceError += (message) =>
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    System.Windows.MessageBox.Show(message, "Lista de amigos",
                        MessageBoxButton.OK, MessageBoxImage.Warning));

            SettingsService.OnPersistenceError += (message) =>
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    System.Windows.MessageBox.Show(message, "Configurações",
                        MessageBoxButton.OK, MessageBoxImage.Warning));

            _settings = SettingsService.Load();
            ApplyLoadedSettings();

            _friends = new ObservableCollection<Friend>(
                DemoMode.IsEnabled ? DemoMode.CreateFriends() : FriendsService.LoadFriends());

            _friendsView = CollectionViewSource.GetDefaultView(_friends);
            _friendsView.SortDescriptions.Add(new SortDescription(nameof(Friend.SortRank), ListSortDirection.Ascending));
            _friendsView.SortDescriptions.Add(new SortDescription(nameof(Friend.Name), ListSortDirection.Ascending));

            LstFriendsSidebar.ItemsSource = _friendsView;

            // View própria: filtrar o foco aqui não afeta a lista de abas.
            _gridView = new CollectionViewSource { Source = _sessions }.View;
            GridSessions.ItemsSource = _gridView;

            _friends.CollectionChanged += (s, ev) => { UpdateSidebarEmptyStates(); SyncAllowedIps(); };
            UpdateSidebarEmptyStates();

            VersionText.Text = "Versão " + AppInfo.Version;
#if DIAG_DETALHADO
            // Build de diagnóstico do dono (ver DetailedDiagnostics): a versão diz qual instalador
            // está rodando, para não confundir com a pública de mesmo número.
            VersionText.Text += " · diagnóstico detalhado (F8 marca o momento)";
#endif
            DetailedDiagnostics.Start();

            if (DemoMode.IsEnabled)
            {
                // Sem servidor, sem consulta de update e sem o aviso da VPN: nada disso cabe
                // numa gravação, e o servidor brigaria pela porta 8080 com o app de verdade.
                Title = "Stream Live (demonstração)";
                UpdatePlayerControlsState();

                // "--demo --tablet": o app do tablet assiste às lives desenhadas. É o teste do
                // modo tablet sem Radmin e sem amigo — e só com o pedido explícito, porque abre
                // uma porta que o --demo puro não abre (só no loopback; o tablet vem pelo cabo).
                if (App.TabletInDemo) StartTabletRelay();
                return;
            }

            var updateResult = await UpdateManager.CheckForUpdatesAsync();
            if (updateResult.HasUpdate)
            {
                _downloadUrl = updateResult.DownloadUrl;
                _downloadChecksumUrl = updateResult.ChecksumUrl;
                UpdateBannerText.Text = $"Uma nova versão ({updateResult.LatestVersion}) está disponível!";
                UpdateBanner.Visibility = Visibility.Visible;
            }

            // O servidor precisa estar no ar antes do primeiro teste de status: senao um amigo
            // apontando para esta maquina (ou o loopback) aparece offline ate o proximo ciclo.
            StartSignalingServer();
            if (_settings.TabletRelay) StartTabletRelay();
            StartStatusTimer();
            _ = NotifyFriendsOfChangeAsync();
            UpdatePlayerControlsState();
            UpdateScreenOverlapWarning();
            StartWidgetBridge();

            LocationChanged += (s2, e2) => UpdateScreenOverlapWarning();
            SizeChanged += (s2, e2) => UpdateScreenOverlapWarning();

            // Por último: o aviso é modal, e só faz sentido aparecer com a janela já montada
            // e o servidor de sinalização de pé.
            CheckVpnOnStartup();

            // Depois do aviso da VPN, que é modal: os dois juntos abririam um por cima do outro.
            if (App.OpenBroadcastOnStartup) HandleWidgetTransmitRequest();
        }

        /// <summary>
        /// Liga o "Iniciar live"/"Encerrar live" do widget da barra (ver <see cref="WidgetBridge"/>).
        /// Falhar aqui não pode impedir o app de abrir: só o widget deixa de enxergá-lo.
        /// </summary>
        private void StartWidgetBridge()
        {
            try
            {
                var dispatcher = System.Windows.Application.Current.Dispatcher;
                _widgetBridge = new WidgetBridge(
                    onTransmitRequested: () => dispatcher.InvokeAsync(HandleWidgetTransmitRequest),
                    onCloseRequested: () => dispatcher.InvokeAsync(CloseFromWidget));
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Widget", "Nao foi possivel abrir a ponte com o widget", ex);
            }
        }

        private void HandleWidgetTransmitRequest()
        {
            DiagnosticLog.Info("Widget", "Iniciar live pedido pelo widget");
            BringToFront();

            var action = WidgetBridge.DecideTransmitAction(
                isBroadcasting: _isBroadcasting,
                canBroadcast: BtnStartStream.IsEnabled && BtnStartStream.Visibility == Visibility.Visible,
                hasOpenDialog: OwnedWindows.Count > 0);

            if (action == WidgetTransmitAction.OpenBroadcastDialog)
                BtnStartStream_Click(this, new RoutedEventArgs());
        }

        /// <summary>
        /// Minimizada ou atrás de outra janela (o caso comum: o pedido vem do widget, com o
        /// jogo na frente). O widget libera o primeiro plano antes de sinalizar; sem isso o
        /// Windows só piscaria o botão na barra.
        /// </summary>
        private void BringToFront()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();

            // Um modal aberto (o de transmitir, a confirmação) é quem precisa do foco.
            foreach (Window owned in OwnedWindows) owned.Activate();
        }

        /// <summary>
        /// "Encerrar live" do widget: igual ao X, mas sem a confirmação — quem pediu já
        /// escolheu encerrar, e a pergunta abriria com o jogo na frente. O Radmin segue a
        /// última escolha da caixa "Fechar o Radmin VPN também".
        /// </summary>
        private void CloseFromWidget()
        {
            DiagnosticLog.Info("Widget", "Encerrar live pedido pelo widget");
            _closeRequestedByWidget = true;

            // Um modal aberto (o de transmitir, por exemplo) fecha antes, e a janela só depois
            // que o ShowDialog dele desenrolou: fechar o dono por baixo de um modal em curso
            // deixaria o clique que o abriu continuando sobre uma janela já fechada.
            var dialogs = OwnedWindows.Cast<Window>().ToList();
            foreach (var dialog in dialogs) dialog.Close();

            if (dialogs.Count == 0) Close();
            else Dispatcher.InvokeAsync(Close, System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>
        /// Sem a Radmin VPN aberta a lista de amigos fica inteira offline sem explicação. Só na
        /// abertura: o timer de status (5 s) já repinta todo mundo assim que a VPN sobe.
        ///
        /// Fechada, o app a abre sozinho, direto na bandeja: o caso comum é ela não ter subido
        /// com o Windows, e perguntar toda vez só adiava o óbvio. O aviso fica para quando não
        /// dá — Radmin não instalado ou que não abriu.
        /// </summary>
        private void CheckVpnOnStartup()
        {
            if (VpnStatusService.IsRunning())
            {
                _ = EnsureRadminOnlineAsync(justStarted: false);
                return;
            }

            if (VpnStatusService.TryStart())
            {
                DiagnosticLog.Info("Radmin", "Radmin VPN estava fechado; aberto na bandeja pelo app");
                ShowTransientStatus("Radmin VPN aberto na bandeja. Seus amigos aparecem em alguns segundos.");
                _ = EnsureRadminOnlineAsync(justStarted: true);
                return;
            }

            var dialog = VpnWarningDialog.Create(VpnStatusService.FindExecutable());
            dialog.Owner = this;
            dialog.ShowDialog();
        }

        /// <summary>
        /// Aberto não basta: o Radmin volta no estado em que foi fechado, e fechar a janela
        /// dele o desliga — então quase sempre ele sobe off-line. Liga sem mostrar nada
        /// (<see cref="RadminPowerService"/>); só avisa quando não conseguiu.
        /// </summary>
        private async Task EnsureRadminOnlineAsync(bool justStarted)
        {
            RadminPowerResult result;
            try
            {
                result = await RadminPowerService.EnsureOnlineAsync(justStarted);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Radmin", "Deixar o Radmin on-line falhou", ex);
                result = RadminPowerResult.Failed;
            }

            if (result == RadminPowerResult.TurnedOn)
            {
                ShowTransientStatus("Radmin VPN ficou on-line. Seus amigos aparecem em alguns segundos.");

                // A sondagem e o aviso da abertura saíram com o Radmin desligado e falharam.
                // A rede virtual leva um instante para subir depois de ligar: duas tentativas
                // cobrem isso sem esperar a sondagem periódica.
                foreach (var wait in new[] { 1000, 2000 })
                {
                    await Task.Delay(wait);
                    await RefreshAllFriendsStatusAsync();
                    await NotifyFriendsOfChangeAsync();
                }
            }
            else if (result == RadminPowerResult.Failed)
                ShowTransientStatus("O Radmin VPN está off-line. Clique com o botão direito no ícone dele, perto do relógio, e em \"Ficar on-line\".");
        }

        /// <summary>
        /// O servidor sobe junto com o app (e não só ao transmitir): é ele que responde ao
        /// STATUS_CHECK dos amigos, o que faz você aparecer como "online" na lista deles.
        /// </summary>
        private void StartSignalingServer()
        {
            _server = new SignalingServer();
            _server.RestrictToAllowedIps = ChkFriendsOnly?.IsChecked != false;
            _server.OnMessageReceived += Server_OnMessageReceived;
            _server.OnConnectionRejected += (ip) =>
            {
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    ShowTransientStatus($"Conexão recusada: {ip} não está na sua lista de amigos."));
            };
            _server.OnOutdatedClient += (ip) =>
            {
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    var friend = _friends?.FirstOrDefault(f =>
                        string.Equals(SignalingServer.NormalizeIp(f.Ip), ip, StringComparison.OrdinalIgnoreCase));
                    ShowTransientStatus($"{friend?.DisplayName ?? ip} tentou entrar com uma versão antiga do Stream Live e precisa atualizar.");
                });
            };
            _server.OnFriendStatusChanged += (ip) =>
            {
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() => RecheckFriendAsync(ip));
            };
            _server.OnViewerCongested += (count) =>
            {
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() => ShowCongestion(count));
            };
            _server.OnClientConnected += (socket) => {
                System.Windows.Application.Current.Dispatcher.Invoke(UpdateViewerCount);
            };
            _server.OnClientDisconnected += (socket) => {
                _hostBroadcast?.RemoveClient(socket.ConnectionInfo.Id.ToString());
                System.Windows.Application.Current.Dispatcher.Invoke(UpdateViewerCount);
            };

            if (!_server.Start("0.0.0.0", 8080))
            {
                BtnStartStream.IsEnabled = false;
                BtnStartStream.ToolTip = "A porta 8080 já está em uso (outra instância do app aberta). " +
                                         "Você pode assistir normalmente, mas não transmitir.";
                System.Windows.MessageBox.Show(
                    "Não foi possível abrir a porta 8080 — provavelmente há outra instância do app aberta.\n\n" +
                    "Você ainda pode assistir às lives dos seus amigos, mas não vai conseguir transmitir por esta janela.",
                    "Transmissão indisponível", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _hostBroadcast = new HostBroadcast(_server);
            // InvokeAsync, e não Invoke: este aviso nasce na thread de captura, e um Invoke
            // bloqueante trava as duas se a thread de UI já estiver esperando a captura parar.
            _hostBroadcast.AudioCaptureError += (error) =>
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    System.Windows.MessageBox.Show(error, "Aviso - Captura de Áudio",
                        MessageBoxButton.OK, MessageBoxImage.Warning));

            _hostBroadcast.BinaryAudioReady += (data) => _server?.BroadcastBinary(data);

            _hostBroadcast.HealthChanged += (aviso) =>
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() => ShowBroadcastHealthWarning(aviso));

            _hostBroadcast.FrameReady += (pixels, width, height) =>
            {
                UpdateHostBitmap(pixels, width, height);
            };

            _hostBroadcast.StatsUpdated += (fps, kbps) =>
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    _hostVideoStats = $"📤 {fps}fps | {kbps:F1} kbps";
                    StatsOverlay.Visibility = Visibility.Visible;
                    StatsText.Text = _hostVideoStats + _hostAudioStats;
                });

            // Sem viewer conectado nao ha audio a enviar, entao o contador so diz algo
            // quando alguem esta assistindo.
            _hostBroadcast.AudioStatsUpdated += (frames) =>
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    _hostAudioStats = _server?.ConnectedClientsCount > 0
                        ? $" | 🔊 {frames}/s"
                        : string.Empty;
                    StatsText.Text = _hostVideoStats + _hostAudioStats;
                });

            SyncAllowedIps();
            UpdateViewerCount();
        }

        /// <summary>Repassa a lista de amigos ao servidor: só esses IPs conseguem conectar.</summary>
        private void SyncAllowedIps()
        {
            if (_server == null || _friends == null) return;
            _server.SetAllowedIps(_friends.Select(f => f.Ip));
        }

        private void ChkFriendsOnly_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkFriendsOnly == null) return;
            if (_server != null) _server.RestrictToAllowedIps = ChkFriendsOnly.IsChecked == true;
            PersistSettings();
        }

        // ───────────────────────────── Modo tablet ─────────────────────────────

        private TabletRelay? _tabletRelay;

        private void ChkTabletRelay_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkTabletRelay == null || _loadingSettings) return;
            PersistSettings();
            if (ChkTabletRelay.IsChecked == true) StartTabletRelay();
            else StopTabletRelay();
        }

        /// <summary>
        /// Liga o repasse para o app do tablet (ver <see cref="TabletRelay"/>). Falhar aqui — porta
        /// ocupada, por exemplo — não pode atrapalhar o resto do app: só o tablet não acha o PC.
        /// </summary>
        private void StartTabletRelay()
        {
            if (_tabletRelay != null) return;
            try
            {
                var dispatcher = System.Windows.Application.Current.Dispatcher;
                _tabletRelay = new TabletRelay(
                    friends: () => dispatcher.CheckAccess()
                        ? (_friends?.ToList() ?? new List<Friend>())
                        : dispatcher.Invoke(() => _friends?.ToList() ?? new List<Friend>()),
                    runOnUi: action => dispatcher.InvokeAsync(action),
                    loopbackOnly: DemoMode.IsEnabled);
                ShowTabletRelayStatus(DemoMode.IsEnabled
                    ? "Ligado só para esta máquina (demonstração): conecte o tablet pelo cabo com adb reverse."
                    : $"Ligado. Abra o Stream Live Tablet no mesmo Wi-Fi (este PC: {DescribeLanAddress()}).");
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Tablet", "nao foi possivel ligar o modo tablet", ex);
                ShowTabletRelayStatus($"Não deu para ligar: a porta {TabletProtocol.DefaultPort} está ocupada por outro programa. Feche-o e marque de novo.");
            }
        }

        private void StopTabletRelay()
        {
            _tabletRelay?.Dispose();
            _tabletRelay = null;
            ShowTabletRelayStatus(null);
        }

        private void ShowTabletRelayStatus(string? text)
        {
            if (TabletRelayStatusText == null) return;
            TabletRelayStatusText.Text = text ?? string.Empty;
            TabletRelayStatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>IPv4 da rede de casa deste PC, só para o texto de ajuda.</summary>
        private static string DescribeLanAddress()
        {
            try
            {
                var lan = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Select(a => a.Address)
                    .FirstOrDefault(a => !System.Net.IPAddress.IsLoopback(a) && TabletProtocol.IsAllowedClient(a));
                return lan?.ToString() ?? "sem rede local";
            }
            catch { return "sem rede local"; }
        }

        /// <summary>
        /// Mostra (ou apaga, com <c>null</c>) o aviso de que a live está no ar sem chegar em
        /// ninguém. Antes o host não tinha como saber: ele vê o próprio preview, que é montado
        /// antes do encoder e da rede, e a sobreposição de fps conta quadros codificados —
        /// não entregues.
        /// </summary>
        private void ShowBroadcastHealthWarning(string? aviso)
        {
            if (BroadcastHealthWarning == null) return;

            // Com a lista recolhida o card não está à vista: o selo da barra de título fica
            // vermelho cheio para o aviso não passar batido.
            LiveTitlePill.Tag = string.IsNullOrEmpty(aviso) ? null : "alerta";

            if (string.IsNullOrEmpty(aviso))
            {
                BroadcastHealthWarning.Visibility = Visibility.Collapsed;
                return;
            }

            BroadcastHealthWarningText.Text = aviso;
            BroadcastHealthWarning.ToolTip = aviso + "\n\nSe isso continuar, gere um relatório " +
                "de diagnóstico em Configurações > Info.";
            BroadcastHealthWarning.Visibility = Visibility.Visible;
        }

        /// <summary>Aviso curto na barra de status, sem roubar o foco com um MessageBox.</summary>
        private readonly System.Windows.Threading.DispatcherTimer _statusToastTimer = new() { Interval = TimeSpan.FromSeconds(6) };

        /// <summary>Aviso rápido no rodapé da janela, que some sozinho.</summary>
        private void ShowTransientStatus(string message)
        {
            StatusToastText.Text = message;
            StatusToast.Visibility = Visibility.Visible;

            _statusToastTimer.Stop();
            _statusToastTimer.Tick -= HideStatusToast;
            _statusToastTimer.Tick += HideStatusToast;
            _statusToastTimer.Start();
        }

        private void HideStatusToast(object? sender, EventArgs e)
        {
            _statusToastTimer.Stop();
            StatusToast.Visibility = Visibility.Collapsed;
        }

        // ───────────────────────────── Status dos amigos ─────────────────────────────

        /// <summary>De quanto em quanto tempo a bolinha de status de cada amigo é revalidada.</summary>
        private static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(5);

        private void StartStatusTimer()
        {
            _statusTimer = new System.Windows.Threading.DispatcherTimer();
            _statusTimer.Interval = StatusPollInterval;
            _statusTimer.Tick += async (s, ev) => await RefreshAllFriendsStatusAsync();
            _statusTimer.Start();

            _ = RefreshAllFriendsStatusAsync();
        }

        private async System.Threading.Tasks.Task RefreshAllFriendsStatusAsync()
        {
            // Um ciclo de cada vez: um amigo offline consome o timeout inteiro, e sem esta
            // trava os ciclos se empilhariam no intervalo curto de atualização.
            if (System.Threading.Interlocked.Exchange(ref _statusRefreshRunning, 1) != 0) return;

            try
            {
                // Em paralelo: em série, uma lista de 8+ amigos offline levaria mais tempo
                // que o próprio intervalo entre atualizações.
                await System.Threading.Tasks.Task.WhenAll(
                    _friends!.ToList().Select(CheckFriendStatusAsync));
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _statusRefreshRunning, 0);
            }

            _friendsView?.Refresh();
            UpdateSidebarEmptyStates();
        }

        private static async System.Threading.Tasks.Task CheckFriendStatusAsync(Friend friend)
        {
            // Status fixo no modo demonstração: sondar IPs fictícios só os deixaria offline.
            if (DemoMode.IsEnabled) return;

            var status = await Services.FriendStatusService.CheckAsync(friend.Ip);
            friend.IsOnline = status.IsOnline;
            friend.IsStreaming = status.IsStreaming;
        }

        /// <summary>
        /// Um amigo avisou que mudou de estado (<see cref="SignalingServer.OnFriendStatusChanged"/>):
        /// sonda só ele, na hora.
        /// </summary>
        private async Task RecheckFriendAsync(string ip)
        {
            var matches = _friends?
                .Where(f => string.Equals(SignalingServer.NormalizeIp(f.Ip), ip, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches == null || matches.Count == 0) return;

            await Task.WhenAll(matches.Select(CheckFriendStatusAsync));
            _friendsView?.Refresh();
            UpdateSidebarEmptyStates();
        }

        /// <summary>
        /// Avisa todos os amigos de que este app mudou de estado (abriu, entrou ou saiu do ar),
        /// para a bolinha mudar na lista deles na hora em vez de até 5 s depois. Só adianta a
        /// sondagem: amigo com versão antiga, ou que não recebeu, vê na sondagem seguinte.
        /// </summary>
        private Task NotifyFriendsOfChangeAsync()
        {
            if (DemoMode.IsEnabled || _friends == null) return Task.CompletedTask;

            var ips = _friends.Select(f => f.Ip).ToList();
            return Task.WhenAll(ips.Select(ip => Services.FriendStatusService.NotifyChangedAsync(ip)));
        }

        private void UpdateSidebarEmptyStates()
        {
            bool hasFriends = _friends != null && _friends.Count > 0;
            SidebarEmptyState.Visibility = hasFriends ? Visibility.Collapsed : Visibility.Visible;

            bool anyOnline = hasFriends && _friends!.Any(f => f.IsOnline);
            SidebarNoneOnline.Visibility = (hasFriends && !anyOnline) ? Visibility.Visible : Visibility.Collapsed;
        }

        // ───────────────────────────── Host ─────────────────────────────

        /// <summary>
        /// Troca a tela sem derrubar a live: o mesmo seletor do "Transmitir", só com as telas.
        /// Era o ComboBox da barra que fazia isso, e ele saiu junto com a escolha de cabeça.
        /// </summary>
        private void BtnChangeScreen_Click(object sender, RoutedEventArgs e)
        {
            if (!_isBroadcasting) return;

            var dialog = BroadcastDialog.ForChange(_selectedSource?.Title);
            dialog.Owner = this;
            if (dialog.ShowDialog() != true || dialog.SelectedSource == null) return;

            _selectedSource = dialog.SelectedSource;
            TxtLiveScreen.Text = _selectedSource.Title;
            _hostBroadcast?.ChangeSource(_selectedSource);
            UpdateChangeScreenTooltip();
            UpdateScreenOverlapWarning();
        }

        private void UpdateChangeScreenTooltip()
        {
            BtnChangeScreen.ToolTip = _selectedSource == null
                ? "Escolher outra tela sem parar a live"
                : $"Transmitindo a {_selectedSource.Title}. Clique para escolher outra sem parar a live.";
        }

        private void BtnTogglePreview_Changed(object sender, RoutedEventArgs e)
        {
            HostPreviewCard.Visibility = BtnTogglePreview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BtnClosePreview_Click(object sender, RoutedEventArgs e)
        {
            BtnTogglePreview.IsChecked = false;
        }

        /// <summary>
        /// Avisa quando a janela do app está no monitor que está sendo transmitido — nesse caso
        /// as lives que você assiste aparecem dentro da sua própria transmissão.
        /// </summary>
        private void UpdateScreenOverlapWarning()
        {
            if (ScreenOverlapWarning == null) return;

            if (!_isBroadcasting || !(_selectedSource is CaptureSource source))
            {
                ScreenOverlapWarning.Visibility = Visibility.Collapsed;
                return;
            }

            try
            {
                var centerX = Left + Width / 2;
                var centerY = Top + Height / 2;
                var bounds = source.ScreenBounds;
                bool onSameScreen = centerX >= bounds.Left && centerX <= bounds.Right
                                 && centerY >= bounds.Top && centerY <= bounds.Bottom;

                ScreenOverlapWarning.Visibility = onSameScreen ? Visibility.Visible : Visibility.Collapsed;
            }
            catch
            {
                ScreenOverlapWarning.Visibility = Visibility.Collapsed;
            }
        }

        private async void Server_OnMessageReceived(Fleck.IWebSocketConnection socket, string message)
        {
            if (_hostBroadcast != null)
                await _hostBroadcast.HandleSignalingAsync(socket.ConnectionInfo.Id.ToString(), message);
        }

        private void UpdateViewerCount()
        {
            if (_server == null) return;

            var names = CurrentViewerNames();
            int count = names.Count;
            ViewerCountText.Text = count == 1 ? "1 assistindo" : $"{count} assistindo";
            UpdateLivePill(count);
            if (_isBroadcasting) _widgetBridge?.SetViewers(names);

            if (count == 0)
            {
                ViewerCountPanel.ToolTip = "Ninguém assistindo ainda";
                return;
            }

            ViewerCountPanel.ToolTip = "Assistindo agora:\n• " + string.Join("\n• ", names);
        }

        /// <summary>"AO VIVO · 2" no selo da barra de título; sem ninguém, só "AO VIVO".</summary>
        internal static string LivePillText(int viewers) =>
            viewers > 0 ? $"AO VIVO · {viewers}" : "AO VIVO";

        private void UpdateLivePill(int viewers)
        {
            LiveTitlePillText.Text = LivePillText(viewers);
            string assistindo = viewers == 1 ? "1 pessoa assistindo" : $"{viewers} pessoas assistindo";
            System.Windows.Automation.AutomationProperties.SetName(LiveTitlePill,
                $"Ao vivo, {assistindo}. Mostrar amigos");
        }

        /// <summary>
        /// O selo traz o card de volta: a lista de amigos recolhe sozinha quando uma live de
        /// amigo está aberta, e é nela que ficam o Parar, o Trocar tela e os avisos.
        /// </summary>
        private void LiveTitlePill_Click(object sender, RoutedEventArgs e)
        {
            // Sem marcar como tratado, o clique sobe para a janela e vira DragMove.
            e.Handled = true;
            SetSidebarOpen(true);
            BtnStopStream.Focus();
        }

        /// <summary>Quem está assistindo a sua live agora, pelo apelido salvo (ou IP).</summary>
        private List<string> CurrentViewerNames()
        {
            // O --demo finge dois amigos assistindo (ver StartDemoBroadcast).
            if (DemoMode.IsEnabled) return _isBroadcasting ? new List<string> { "Bruno", "Diego" } : new List<string>();
            if (_server == null) return new List<string>();

            // IP conhecido vira o apelido salvo; desconhecido aparece como IP mesmo.
            return _server.ConnectedClientIps.Select(ip =>
            {
                var friend = _friends?.FirstOrDefault(f =>
                    string.Equals(SignalingServer.NormalizeIp(f.Ip), ip, StringComparison.OrdinalIgnoreCase));
                return friend != null ? friend.DisplayName : ip;
            }).ToList();
        }

        // ─────────────────────── Viewer com a conexão ruim (lado host) ───────────────────────

        private System.Windows.Threading.DispatcherTimer? _congestionTimer;
        private DateTime _lastCongestionUtc = DateTime.MinValue;
        private int _congestedViewers;

        /// <summary>
        /// Troca a contagem de viewers por um aviso enquanto alguém não estiver dando conta de
        /// receber. Sem isto, o host só via "o áudio sumiu para o fulano" e nada dizia que o
        /// gargalo era a rede do outro lado — parecia bug do app.
        /// </summary>
        private void ShowCongestion(int count)
        {
            _congestedViewers = count;
            _lastCongestionUtc = DateTime.UtcNow;

            if (_congestionTimer == null)
            {
                _congestionTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(2)
                };
                _congestionTimer.Tick += (_, _) =>
                {
                    if (DateTime.UtcNow - _lastCongestionUtc < TimeSpan.FromSeconds(4))
                    {
                        RenderCongestion();
                    }
                    else
                    {
                        _congestionTimer!.Stop();
                        UpdateViewerCount();
                    }
                };
            }

            if (!_congestionTimer.IsEnabled) _congestionTimer.Start();
            RenderCongestion();
        }

        private void RenderCongestion()
        {
            ViewerCountText.Text = _congestedViewers == 1
                ? "1 com conexão ruim"
                : $"{_congestedViewers} com conexão ruim";

            ViewerCountPanel.ToolTip =
                "A rede de quem está assistindo não está dando conta. O áudio dessas pessoas está " +
                "sendo descartado para a live não travar para as outras — não é problema da sua conexão.";
        }

        private async void BtnStartStream_Click(object sender, RoutedEventArgs e)
        {
            var dialog = BroadcastDialog.ForStart(_friends, _lastRoomPassword, _selectedSource?.Title);
            dialog.Owner = this;
            if (dialog.ShowDialog() != true || dialog.SelectedSource == null) return;

            var selectedSource = dialog.SelectedSource;
            _selectedSource = selectedSource;
            _lastRoomPassword = dialog.Password ?? string.Empty;
            var invitedIps = dialog.InvitedIps;

            _isBroadcasting = true;
            TxtLiveScreen.Text = selectedSource.Title;
            UpdateLivePill(0);
            LiveTitlePill.Visibility = Visibility.Visible;
            BtnStartStream.Visibility = Visibility.Collapsed;
            BtnStopStream.Visibility = Visibility.Visible;
            BtnChangeScreen.Visibility = Visibility.Visible;
            UpdateChangeScreenTooltip();
            BtnTogglePreview.Visibility = Visibility.Visible;
            ViewerCountPanel.Visibility = Visibility.Visible;
            LiveBadge.Visibility = Visibility.Visible;
            PrivateBadge.Visibility = invitedIps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            PrivateBadge.ToolTip = invitedIps.Count == 1
                ? "Live privada — 1 amigo convidado. Os demais veem você como offline."
                : $"Live privada — {invitedIps.Count} amigos convidados. Os demais veem você como offline.";
            UpdateScreenOverlapWarning();

            // As lives abertas silenciam: o som delas voltaria para os seus viewers pelo loopback.
            ApplyBroadcastMuteToSessions(true);

            if (DemoMode.IsEnabled)
            {
                StartDemoBroadcast();
                return;
            }

            if (_hostBroadcast == null) return;

            try
            {
                await _hostBroadcast.StartAsync(new BroadcastSettings
                {
                    Source = selectedSource,
                    RoomPassword = _lastRoomPassword,
                    InvitedIps = invitedIps,
                    ExcludedAudioProcessId = ResolveExcludedAudioPid()
                });

                // Só depois que subiu de fato: falhando, o widget nunca chega a mostrar "ao vivo".
                _widgetBridge?.SetLive(true);
                UpdateViewerCount();
                _ = NotifyFriendsOfChangeAsync();
            }
            catch (Exception ex)
            {
                // A janela já tinha ido para "AO VIVO" (resposta imediata ao clique); sem
                // desfazer, ela seguia dizendo que a live estava no ar. O HostBroadcast não
                // anunciou nada aos amigos — só a tela precisa voltar.
                DiagnosticLog.Error("Live", "Falha ao iniciar a transmissão", ex);
                ResetBroadcastUi();
                BtnStartStream.IsEnabled = true;
                System.Windows.MessageBox.Show(this,
                    "Não foi possível iniciar a transmissão.\n\n" +
                    "Confira se a tela escolhida ainda existe e se o antivírus não bloqueou o app. " +
                    "Se continuar, gere o relatório de diagnóstico nas configurações.",
                    "Transmitir", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void BtnStopStream_Click(object sender, RoutedEventArgs e)
        {
            // A janela volta ao estado "parado" na hora; a desmontagem vem logo atrás, fora da
            // thread de UI. O botão de transmitir fica desabilitado nesse intervalo para não
            // subir uma live nova por cima da que ainda está sendo encerrada.
            ResetBroadcastUi();

            if (_hostBroadcast != null)
            {
                await _hostBroadcast.StopAsync();
                _ = NotifyFriendsOfChangeAsync();
            }

            BtnStartStream.IsEnabled = true;
        }

        /// <summary>Volta a janela ao estado "sem live", e deixa o Transmitir desabilitado.</summary>
        private void ResetBroadcastUi()
        {
            _isBroadcasting = false;
            _widgetBridge?.SetLive(false);
            BtnStartStream.Visibility = Visibility.Visible;
            BtnStartStream.IsEnabled = false;
            BtnStopStream.Visibility = Visibility.Collapsed;
            BtnChangeScreen.Visibility = Visibility.Collapsed;
            BtnTogglePreview.Visibility = Visibility.Collapsed;
            BtnTogglePreview.IsChecked = false;
            ViewerCountPanel.Visibility = Visibility.Collapsed;
            LiveBadge.Visibility = Visibility.Collapsed;
            LiveTitlePill.Visibility = Visibility.Collapsed;
            PrivateBadge.Visibility = Visibility.Collapsed;
            ScreenOverlapWarning.Visibility = Visibility.Collapsed;
            ShowBroadcastHealthWarning(null);

            // Devolve o som só das lives que o próprio app silenciou.
            ApplyBroadcastMuteToSessions(false);

            VideoPlayer.Source = null;
            _hostBitmap = null;
            StatusText.Text = "Sem sinal";
            StatusText.Visibility = Visibility.Visible;
            StatsOverlay.Visibility = Visibility.Collapsed;

            _demoHostFeed?.Dispose();
            _demoHostFeed = null;
        }

        private DemoFeed? _demoHostFeed;

        /// <summary>
        /// Transmissão de mentira do <c>--demo</c>: o preview mostra uma cena desenhada em vez
        /// da tela (que é a de quem está gravando), e o contador finge dois amigos assistindo.
        /// </summary>
        private void StartDemoBroadcast()
        {
            _demoHostFeed = new DemoFeed(DemoScene.Plataforma, rgb32: true);
            _demoHostFeed.FrameReady += (pixels, width, height) =>
            {
                UpdateHostBitmap(pixels, width, height);
            };

            StatsOverlay.Visibility = Visibility.Visible;
            StatsText.Text = "📤 30fps | 2480.0 kbps | 🔊 50/s";
            ViewerCountText.Text = "2 assistindo";
            UpdateLivePill(2);
            ViewerCountPanel.ToolTip = "Assistindo agora:\n• Bruno\n• Diego";
            BtnTogglePreview.IsChecked = true;
        }

        private void ApplyBroadcastMuteToSessions(bool broadcasting)
        {
            foreach (var session in _sessions.ToList())
            {
                session.ApplyBroadcastMute(broadcasting);
            }
        }

        private volatile bool _hostPreviewVisible;

        /// <summary>
        /// Leva o quadro capturado para a prévia do host. Só com a prévia visível: antes, cada
        /// quadro (até 60/s, ~8 MB em 1080p) era copiado na thread de UI mesmo com ela escondida
        /// — medido, 0,5 a 0,9 ms por quadro jogados fora.
        /// </summary>
        private void UpdateHostBitmap(byte[] pixelData, int width, int height)
        {
            if (!_hostPreviewVisible) return;

            System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (_hostBitmap == null || _hostBitmap.PixelWidth != width || _hostBitmap.PixelHeight != height || _hostBitmap.Format != PixelFormats.Bgr32)
                {
                    _hostBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                    VideoPlayer.Source = _hostBitmap;
                }

                StatusText.Visibility = Visibility.Collapsed;
                _hostBitmap.Lock();
                Marshal.Copy(pixelData, 0, _hostBitmap.BackBuffer, pixelData.Length);
                _hostBitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
                _hostBitmap.Unlock();
            });
        }

        // ───────────────────────────── Assistir ─────────────────────────────

        private async void FriendCard_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is FrameworkElement element) || !(element.DataContext is Friend friend)) return;
            await ToggleFriendSessionAsync(friend);
        }

        private async System.Threading.Tasks.Task ToggleFriendSessionAsync(Friend friend)
        {
            var existing = _sessions.FirstOrDefault(s => s.Friend == friend);
            if (existing != null)
            {
                CloseSession(existing);
                return;
            }

            // Sem live no ar não há o que assistir. O card já fica inerte nesse estado; esta
            // guarda cobre o caminho por código (e a corrida com a checagem de 30s).
            if (!friend.IsOnline || !friend.IsStreaming)
            {
                await CheckFriendStatusAsync(friend);
                _friendsView?.Refresh();

                if (!friend.IsOnline || !friend.IsStreaming)
                {
                    ShowTransientStatus(friend.IsOnline
                        ? $"{friend.DisplayName} está online, mas não está transmitindo."
                        : $"{friend.DisplayName} está offline.");
                    return;
                }
            }

            var session = new ViewerSession(friend);
            session.PasswordRequested += Session_PasswordRequested;
            session.LiveEnded += Session_LiveEnded;
            if (_isBroadcasting) session.ApplyBroadcastMute(true);

            _sessions.Add(session);
            SetActiveSession(session);

            try
            {
                await session.ConnectAsync();
            }
            catch (Exception ex)
            {
                // O texto da exceção (de socket, de WebRTC) não diz nada a quem só quer assistir;
                // ele vai para o diagnóstico, e a tela fica com o que dá para fazer.
                DiagnosticLog.Error("Viewer", $"Falha ao conectar com {friend.DisplayName}", ex);
                System.Windows.MessageBox.Show(this,
                    $"Não foi possível conectar à live de {friend.DisplayName}.\n\n" +
                    "Confira se a Radmin VPN está aberta dos dois lados e tente de novo.",
                    "Assistir", MessageBoxButton.OK, MessageBoxImage.Warning);
                CloseSession(session);
            }
        }

        private void Session_PasswordRequested(ViewerSession session, bool previousAttemptFailed)
        {
            var dialog = RoomPasswordDialog.ForViewer(session.FriendName, previousAttemptFailed);
            dialog.Owner = this;

            if (dialog.ShowDialog() == true)
            {
                session.SubmitPassword(dialog.Password);
            }
            else
            {
                session.CancelPassword();
                CloseSession(session);
            }
        }

        /// <summary>O host encerrou: a célula sai sozinha e o aviso fica no rodapé.</summary>
        private void Session_LiveEnded(ViewerSession session, string notice)
        {
            if (!_sessions.Contains(session)) return;
            CloseSession(session);
            ShowTransientStatus(notice);
        }

        private void CloseSession(ViewerSession session)
        {
            if (session == null) return;

            session.PasswordRequested -= Session_PasswordRequested;
            session.LiveEnded -= Session_LiveEnded;
            // Dispose, e não só Disconnect: a sessão carrega o timer do vigia de vídeo parado,
            // que sem isto continuaria rodando depois de a célula sair da grade.
            session.Dispose();
            _sessions.Remove(session);

            if (ActiveSession == session)
            {
                SetActiveSession(_sessions.FirstOrDefault());
            }

            if (_activePip != null && _sessions.Count == 0)
            {
                _activePip.Close();
                _activePip = null;
            }
        }

        private void SetActiveSession(ViewerSession? session)
        {
            if (ActiveSession == session)
            {
                UpdatePlayerControlsState();
                return;
            }

            if (ActiveSession != null)
            {
                ActiveSession.IsActive = false;
                ActiveSession.PropertyChanged -= ActiveSession_PropertyChanged;
            }

            ActiveSession = session;

            if (ActiveSession != null)
            {
                ActiveSession.IsActive = true;
                ActiveSession.PropertyChanged += ActiveSession_PropertyChanged;
                if (ActiveSession.VideoBitmap != null) _activePip?.SetBitmap(ActiveSession.VideoBitmap);
            }

            UpdatePlayerControlsState();
        }

        /// <summary>Mantém volume, mudo e foco da barra apontando para a live ativa.</summary>
        private void UpdatePlayerControlsState()
        {
            bool hasSession = ActiveSession != null;
            VolumeControls.Visibility = hasSession ? Visibility.Visible : Visibility.Collapsed;

            // Com uma live só, focar não muda nada na tela: o botão só aparece a partir de duas.
            ToggleFocus.Visibility = (hasSession && _sessions.Count > 1) ? Visibility.Visible : Visibility.Collapsed;

            _syncingToggles = true;
            BtnMute.IsChecked = hasSession && ActiveSession!.IsMuted;
            ToggleFocus.IsChecked = hasSession && _focusedSession == ActiveSession;
            _syncingToggles = false;
        }

        private void ActiveSession_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ViewerSession.IsMuted))
            {
                System.Windows.Application.Current.Dispatcher.InvokeAsync(UpdatePlayerControlsState);
                return;
            }

            if (e.PropertyName == nameof(ViewerSession.VideoBitmap) && _activePip != null)
            {
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                        var bitmap = ActiveSession?.VideoBitmap;
                        if (bitmap != null) _activePip?.SetBitmap(bitmap);
                    });
            }
        }

        private void Sessions_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            // Abrir ou fechar uma live devolve a grade: com o foco preso em uma delas, a nova
            // entraria filtrada e simplesmente nao apareceria.
            if (_focusedSession != null) SetFocusedSession(null);

            UpdateViewerLayout();
            _friendsView?.Refresh();
        }

        private void UpdateViewerLayout()
        {
            int count = _sessions.Count;

            // Limpar so o campo nao basta: o filtro do CollectionView fecha sobre ele e, com
            // ele nulo, passaria a esconder tudo -- a grade ficava vazia depois de fechar a
            // live que estava em foco.
            if (_focusedSession != null && !_sessions.Contains(_focusedSession))
            {
                _focusedSession = null;
                if (_gridView != null)
                {
                    _gridView.Filter = null;
                    _gridView.Refresh();
                }
            }

            int visible = _focusedSession != null ? 1 : count;
            GridColumns = visible <= 1 ? 1 : (visible == 2 ? 2 : (visible <= 4 ? 2 : 3));
            ViewerEmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (count == 0)
            {
                ViewerEmptyText.Text = "Clique em um amigo à esquerda para assistir";
            }

            // Com uma live só a sidebar sai da frente e volta quando o mouse encosta na borda esquerda.
            // Sem lives a lista fica aberta; com live ela recolhe e a aba a traz de volta,
            // empurrando o vídeo em vez de cobrir.
            SetSidebarOpen(count == 0);

            bool hasSessions = count > 0;

            // Sem live, tela cheia e teatro prendem: a barra do player some (abaixo) e o botão
            // de amigos já fica escondido nesses modos — só o Esc tirava dali, sem nada na tela
            // dizendo isso. Acontecia quando o host encerrava com você em tela cheia.
            if (!hasSessions && TitleBarGrid.Visibility == Visibility.Collapsed) ExitFullscreen();

            // Sem live os controles do player não têm o que controlar — e, só com opacidade
            // zero, continuavam no Tab: o foco sumia em botões invisíveis.
            VideoControlsBar.Visibility = hasSessions ? Visibility.Visible : Visibility.Collapsed;

            // Sem live a lista de amigos fica sempre aberta e o puxador não tem o que fazer:
            // fora do Tab, senão o foco cai num botão invisível.
            SidebarHandle.IsTabStop = hasSessions;
        }

        private void SidebarHandle_Click(object sender, RoutedEventArgs e)
        {
            // Sem marcar como tratado, o clique sobe para a janela e vira DragMove.
            e.Handled = true;
            SetSidebarOpen(SidebarPanel.Visibility != Visibility.Visible);
        }

        // Os puxadores da lateral e do painel de cima são botões (antes, Borders só de mouse:
        // com uma live aberta a lista de amigos recolhia e o teclado não tinha como trazê-la de
        // volta). Ficam invisíveis até o mouse passar; pelo teclado, acendem ao receber foco.
        private void FloatingHandle_GotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
            => ShowVideoControls();

        private void SetSidebarOpen(bool open)
        {
            SidebarPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            SidebarColumn.Width = open ? new GridLength(230) : new GridLength(0);
            SidebarHandleArrow.Text = open ? "\uE76B" : "\uE76C";
            SidebarHandle.ToolTip = open ? "Esconder amigos" : "Mostrar amigos";
            System.Windows.Automation.AutomationProperties.SetName(SidebarHandle, (string)SidebarHandle.ToolTip);
        }

        /// <summary>Em teatro e tela cheia nada além do vídeo fica na tela.</summary>
        private void SetSidebarChromeVisible(bool visible)
        {
            SidebarHandle.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) SyncFloatingHandle(SidebarHandle);
            if (!visible)
            {
                SidebarPanel.Visibility = Visibility.Collapsed;
                SidebarColumn.Width = new GridLength(0);
            }
            else
            {
                // Devolve sidebar, abinha do painel de cima e faixa de abas conforme o número
                // de lives; voltar tudo direto acendia a faixa vazia com zero lives.
                UpdateViewerLayout();
            }
        }

        private void StreamTab_OnCloseRequested(ViewerSession session) => CloseSession(session);

        /// <summary>
        /// Botão "Reconectar" da célula. Existe porque, esgotadas as tentativas automáticas, a
        /// sessão morta continuava ocupando a grade sem nenhum caminho de volta além de fechar
        /// pelo X e reabrir a live pela lista de amigos.
        /// </summary>
        private async void StreamTab_OnRetryRequested(ViewerSession session)
        {
            if (session == null) return;

            try
            {
                await session.RetryAsync();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Viewer", $"Falha ao reconectar em {session.FriendName}", ex);
                ShowTransientStatus($"Não deu para reconectar em {session.FriendName}. Confira se a live dele ainda está no ar.");
            }
        }

        /// <summary>
        /// Clique numa live: ela vira a ativa e, se houver outras na grade, entra em foco
        /// total. O clique seguinte devolve a grade. Com uma live só não há o que alternar.
        /// </summary>
        private void StreamTab_OnFocusRequested(ViewerSession session)
        {
            SetActiveSession(session);
            if (_sessions.Count <= 1) return;
            SetFocusedSession(_focusedSession == session ? null : session);
        }

        /// <summary>
        /// Deixa só uma live na tela sem desconectar as outras — elas seguem recebendo vídeo
        /// e voltam quando o foco é desligado.
        /// </summary>
        private void SetFocusedSession(ViewerSession? session)
        {
            _focusedSession = session;

            if (_gridView != null)
            {
                _gridView.Filter = _focusedSession == null
                    ? (Predicate<object>?)null
                    : (o => ReferenceEquals(o, _focusedSession));
                _gridView.Refresh();
            }

            UpdateViewerLayout();
            UpdatePlayerControlsState();
        }

        private void ToggleFocus_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingToggles) return;
            SetFocusedSession(ToggleFocus.IsChecked == true ? ActiveSession : null);
        }

        private void ToggleStats_Changed(object sender, RoutedEventArgs e)
        {
            ShowStats = ToggleStats.IsChecked == true;
        }

        private void BtnMute_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingToggles || ActiveSession == null) return;

            bool wantMuted = BtnMute.IsChecked == true;
            if (ActiveSession.IsMuted != wantMuted) ActiveSession.ToggleMute();
        }

        private void StreamTab_OnActivated(ViewerSession session) => SetActiveSession(session);

        private void BtnManageFriends_Click(object sender, RoutedEventArgs e)
        {
            if (_friends == null) return;

            var dialog = new ManageFriendsDialog(_friends) { Owner = this };
            dialog.FriendAdded += (friend) => { _ = CheckFriendStatusAsync(friend); };
            dialog.ShowDialog();

            SyncAllowedIps();
            _ = RefreshAllFriendsStatusAsync();
            UpdateSidebarEmptyStates();
        }

        // ───────────────────────────── Controles de vídeo ─────────────────────────────

        private void BtnPip_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingToggles) return;

            if (BtnPip.IsChecked == true)
            {
                if (ActiveSession?.VideoBitmap == null)
                {
                    SyncToggle(BtnPip, false);
                    return;
                }

                _activePip = new PipWindow(ActiveSession.VideoBitmap, v => ActiveSession?.SetVolumeFromPip(v));
                _activePip.OnRestoreRequested += () => {
                    System.Windows.Application.Current.Dispatcher.Invoke(() => {
                        WindowState = WindowState.Normal;
                        Activate();
                        _activePip?.Close();
                    });
                };
                _activePip.Closed += (s, ev) => {
                    _activePip = null;
                    SyncToggle(BtnPip, false);
                };
                _activePip.Show();
                WindowState = WindowState.Minimized;
            }
            else
            {
                _activePip?.Close();
                _activePip = null;
                WindowState = WindowState.Normal;
                Activate();
            }
        }

        private void BtnFullscreen_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingToggles) return;

            if (BtnFullscreen.IsChecked == true) EnterFullscreen();
            else ExitFullscreen();
        }

        private void BtnTheater_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingToggles) return;

            if (BtnTheater.IsChecked == true) EnterTheaterMode();
            else ExitFullscreen();
        }

        /// <summary>Ajusta o visual do toggle sem disparar o handler correspondente.</summary>
        private void SyncToggle(System.Windows.Controls.Primitives.ToggleButton toggle, bool isChecked)
        {
            _syncingToggles = true;
            toggle.IsChecked = isChecked;
            _syncingToggles = false;
        }

        private void VideoPlayer_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                if (TitleBarGrid.Visibility == Visibility.Collapsed) ExitFullscreen();
                else EnterFullscreen();
            }
        }

        private WindowState _previousWindowState = WindowState.Normal;

        private void EnterFullscreen()
        {
            _previousWindowState = WindowState;
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, null);
            Visibility = Visibility.Collapsed;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            WindowState = WindowState.Maximized;
            Visibility = Visibility.Visible;
            TitleBarGrid.Visibility = Visibility.Collapsed;
            OverlayGrid.Visibility = Visibility.Visible;
            ApplyImmersiveMargins(true);
            SetSidebarChromeVisible(false);
            SyncToggle(BtnFullscreen, true);
            SyncToggle(BtnTheater, false);
        }

        private void EnterTheaterMode()
        {
            WindowStyle = WindowStyle.None;
            TitleBarGrid.Visibility = Visibility.Collapsed;
            OverlayGrid.Visibility = Visibility.Visible;
            ApplyImmersiveMargins(true);
            SetSidebarChromeVisible(false);
            SyncToggle(BtnTheater, true);
            SyncToggle(BtnFullscreen, false);
        }

        private void ExitFullscreen()
        {
            Topmost = false;
            var chrome = new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 32,
                ResizeBorderThickness = new Thickness(5),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0)
            };
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, chrome);

            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _previousWindowState;
            TitleBarGrid.Visibility = Visibility.Visible;
            OverlayGrid.Visibility = Visibility.Collapsed;
            ApplyImmersiveMargins(false);
            SetSidebarChromeVisible(true);
            SyncToggle(BtnTheater, false);
            SyncToggle(BtnFullscreen, false);
        }

        /// <summary>
        /// Teste na máquina do dono (<c>CLAUDE_SEGUNDA_TELA=1</c>): a tela principal costuma estar
        /// com um jogo em tela cheia, então a janela abre centralizada num monitor que não é o
        /// principal e sem roubar o foco. Sem a variável, ou com um monitor só, nada muda.
        /// </summary>
        private void PlaceOnSecondaryScreenIfAsked()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_SEGUNDA_TELA") != "1") return;

            var secondary = WindowHelper.GetCapturableScreens().FirstOrDefault(s => !s.IsPrimary);
            if (secondary == null) return;

            // Os limites vêm em pixels; a janela ainda não tem DPI próprio, vale o do sistema.
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            var b = secondary.ScreenBounds;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = b.Left / dpi.DpiScaleX + (b.Width / dpi.DpiScaleX - Width) / 2;
            Top = b.Top / dpi.DpiScaleY + (b.Height / dpi.DpiScaleY - Height) / 2;
            ShowActivated = false;
        }

        private void UpdateMaximizedInset()
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            int frame = WindowHelper.MaximizedFramePixels((uint)Math.Round(dpi.PixelsPerInchY));
            RootGrid.Margin = WindowHelper.MaximizedInset(WindowState, ResizeMode, frame, dpi.DpiScaleY);
        }

        private void ApplyImmersiveMargins(bool immersive)
        {
            // Entrar/sair da tela cheia troca o ResizeMode sem necessariamente mudar o estado.
            UpdateMaximizedInset();
            ViewerArea.Margin = immersive ? new Thickness(0) : new Thickness(15, 0, 15, 15);
            VideoControlsGradient.CornerRadius = immersive ? new CornerRadius(0) : new CornerRadius(0, 0, 12, 12);
        }

        // ───────────────────────────── Janela ─────────────────────────────

        private void Window_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.Left && e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            {
                this.DragMove();
            }
        }

        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
#if DIAG_DETALHADO
            // F8 marca a travadinha no diagnóstico detalhado, na hora em que ela acontece.
            if (e.Key == System.Windows.Input.Key.F8)
            {
                var stamp = DateTime.Now.ToString("HH:mm:ss");
                DetailedDiagnostics.Mark($"F8 apertado às {stamp}");
                ShowTransientStatus($"Marcado às {stamp} no diagnóstico detalhado");
                e.Handled = true;
                return;
            }
#endif
            if (e.Key == System.Windows.Input.Key.Escape && SettingsModalOverlay.Visibility == Visibility.Visible)
            {
                CloseSettings();
                e.Handled = true;
                return;
            }

            if (e.Key == System.Windows.Input.Key.Escape && WindowStyle == WindowStyle.None)
            {
                ExitFullscreen();
            }
        }

        private void MainWindow_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            Cursor = System.Windows.Input.Cursors.Arrow;
            _mouseIdleTimer.Stop();
            _mouseIdleTimer.Start();

            if (ViewerArea.IsMouseOver || VideoControlsButtons.IsMouseOver || SidebarHandle.IsMouseOver)
            {
                ShowVideoControls();
            }
        }

        private void MouseIdleTimer_Tick(object? sender, EventArgs e)
        {
            _mouseIdleTimer.Stop();

            // Enquanto o mouse estiver na barra ou num dos botões flutuantes, nada some.
            if (VideoControlsButtons.IsMouseOver || SidebarHandle.IsMouseOver
                || VideoControlsBar.IsKeyboardFocusWithin || SidebarHandle.IsKeyboardFocused)
            {
                _mouseIdleTimer.Start();
                return;
            }

            HideVideoControls();
            if (WindowStyle == WindowStyle.None) Cursor = System.Windows.Input.Cursors.None;
        }

        private void ShowVideoControls() => FadeVideoControls(1.0, true);

        private void HideVideoControls() => FadeVideoControls(0.0, false);

        private void FadeVideoControls(double target, bool interactive)
        {
            if (Math.Abs(VideoControlsBar.Opacity - target) < 0.01 && VideoControlsBar.IsHitTestVisible == interactive) return;

            var fade = new System.Windows.Media.Animation.DoubleAnimation
            {
                To = target,
                Duration = TimeSpan.FromMilliseconds(160)
            };

            VideoControlsBar.IsHitTestVisible = interactive;
            VideoControlsBar.BeginAnimation(OpacityProperty, fade);

            // O botão de amigos vive sobre o vídeo e aparece junto com o resto.
            if (SidebarHandle.Visibility == Visibility.Visible)
            {
                SidebarHandle.IsHitTestVisible = interactive;
                SidebarHandle.BeginAnimation(OpacityProperty, fade);
            }
        }

        /// <summary>
        /// Alinha um botão flutuante ao estado atual da barra do player.
        ///
        /// Os dois botões nascem com <c>Opacity="0"</c> e só acendem dentro do fade, mas o fade
        /// desiste na primeira linha quando a barra já está no estado pedido. Quem abrisse uma
        /// live com o mouse sobre a janela — os controles já acesos — ganhava a abinha em
        /// <c>Visible</c> e opacidade zero: ela só aparecia depois de o mouse parar, tudo sumir
        /// e voltar. Aqui a opacidade é copiada da barra na hora em que o botão entra na tela.
        /// </summary>
        private void SyncFloatingHandle(UIElement handle)
        {
            // Sem soltar a animação, o valor animado tem precedência e o Opacity abaixo não pega.
            handle.BeginAnimation(OpacityProperty, null);
            handle.Opacity = VideoControlsBar.Opacity;
            handle.IsHitTestVisible = VideoControlsBar.IsHitTestVisible;
        }

        private async void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_downloadUrl)) return;

            // Largura travada durante o download: o texto muda a cada ponto percentual, e o
            // botão não deve ficar pulando de tamanho.
            BtnUpdate.MinWidth = BtnUpdate.ActualWidth;
            BtnUpdate.Content = "Baixando...";
            BtnUpdate.IsEnabled = false;
            BtnDismissUpdate.IsEnabled = false;

            var progress = new Progress<int>(percent => BtnUpdate.Content = $"Baixando {percent}%");
            bool started = await UpdateManager.DownloadAndInstallUpdateAsync(_downloadUrl, _downloadChecksumUrl, progress);
            if (started) return; // o app está fechando para o instalador rodar

            BtnUpdate.Content = "Tentar de novo";
            BtnUpdate.IsEnabled = true;
            BtnDismissUpdate.IsEnabled = true;
        }

        private void BtnDismissUpdate_Click(object sender, RoutedEventArgs e)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void BtnMaximize_Click(object sender, RoutedEventArgs e)
            => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        private void BtnSettingsModal_Click(object sender, RoutedEventArgs e)
        {
            // Lido na abertura: o caminho só se define depois que a captura sobe, e pode
            // trocar sozinho no meio da transmissão.
            UpdateCaptureModeText();
            SettingsModalOverlay.Visibility = Visibility.Visible;

            // O foco ficava na engrenagem, atrás da camada: o Tab percorria a janela de trás
            // e o leitor de tela nem percebia que algo tinha aberto. Leva o foco para dentro
            // depois do layout (antes disso o painel ainda não tem nada focável).
            Dispatcher.BeginInvoke(new Action(() =>
                SettingsModalPanel.MoveFocus(new System.Windows.Input.TraversalRequest(
                    System.Windows.Input.FocusNavigationDirection.First))),
                System.Windows.Threading.DispatcherPriority.Input);
        }

        private void BtnCloseSettingsModal_Click(object sender, RoutedEventArgs e) => CloseSettings();

        /// <summary>Fecha o painel de configurações e devolve o foco a quem o abriu.</summary>
        private void CloseSettings()
        {
            SettingsModalOverlay.Visibility = Visibility.Collapsed;
            BtnSettings.Focus();
        }

        /// <summary>
        /// BelowNormal é intencional e não é mais opcional: o app cede CPU aos outros
        /// programas — o jogo que você está transmitindo, principalmente. Isto já foi a opção
        /// "Modo leve"; na prática ninguém a desligava, e o caminho Normal só existia no papel.
        /// </summary>
        private static void ApplyLowProcessPriority()
        {
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch { }
        }

        /// <summary>
        /// Reflete nos controles o que foi lido do settings.json. A trava evita que essa carga
        /// regrave o arquivo que acabou de ser lido.
        /// </summary>
        private void ApplyLoadedSettings()
        {
            _loadingSettings = true;
            try
            {
                ChkFriendsOnly.IsChecked = _settings.RestrictToFriends;
                ChkTabletRelay.IsChecked = _settings.TabletRelay;
            }
            finally
            {
                _loadingSettings = false;
            }

            // O servidor ainda não existe aqui — sobe logo abaixo, já lendo ChkFriendsOnly.
            ApplyLowProcessPriority();
        }

        /// <summary>Grava o estado atual dos controles de configuração.</summary>
        private void PersistSettings()
        {
            if (_loadingSettings) return;

            _settings.RestrictToFriends = ChkFriendsOnly?.IsChecked != false;
            _settings.TabletRelay = ChkTabletRelay?.IsChecked == true;

            SettingsService.Save(_settings);
        }

        private Services.AppSettings _settings = new();

        // O áudio do Discord fica sempre FORA da transmissão: sem isso a voz dos outros sai
        // pelos seus alto-falantes, o loopback recaptura e a mesa inteira se escuta em eco.
        // Já foi uma escolha nas configurações; era sempre este o valor.
        private const string ExcludedAudioProcess = "Discord";

        /// <summary>
        /// PID do Discord, ou 0 quando ele não está aberto — e o 0 faz a captura voltar ao
        /// loopback do sistema inteiro, sem exclusão nenhuma.
        /// </summary>
        private static uint ResolveExcludedAudioPid()
            => Services.AudioExclusionService.ResolvePid(ExcludedAudioProcess);

        /// <summary>
        /// Mostra qual caminho de captura está valendo. O DXGI cai sozinho para o GDI em
        /// máquinas onde a duplicação não funciona (RDP, GPU híbrida, driver antigo), e sem
        /// isso na tela o usuário só percebia pela queda de desempenho, sem saber a causa.
        /// </summary>
        private void UpdateCaptureModeText()
        {
            if (CaptureModeText == null) return;

            var mode = _hostBroadcast?.ActiveCaptureMode ?? "—";
            CaptureModeText.Text = mode switch
            {
                "DXGI" => "Modo de captura: DXGI (Desktop Duplication) — o caminho rápido.",
                "GDI" => "Modo de captura: GDI — mais pesado; é a reserva usada quando a duplicação não está disponível.",
                _ => "Modo de captura: — (definido quando a transmissão começa)"
            };
        }

        private void GithubLink_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppInfo.RepositoryUrl,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        /// <summary>
        /// Junta os registros do app num .zip na Área de Trabalho e abre o Explorer com ele
        /// selecionado.
        ///
        /// O passo do Explorer não é enfeite: sem ele, o caminho dos logs só aparecia no
        /// MessageBox de erro inesperado, e pedir a um amigo que navegue até %LOCALAPPDATA%
        /// não é um pedido razoável. Com o arquivo já selecionado, basta arrastar no Discord.
        /// </summary>
        private void BtnDiagnosticReport_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // O cabeçalho vai atualizado, com o estado de agora: o log pode ter começado
                // dias atrás, e o que interessa é a live que acabou de dar problema.
                DiagnosticLog.Session(DescreverEstadoAtual());

                var destino = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    $"StreamLive-diagnostico-{DateTime.Now:yyyyMMdd-HHmm}.zip");

                if (System.IO.File.Exists(destino)) System.IO.File.Delete(destino);

                int incluidos = 0;
                using (var zip = System.IO.Compression.ZipFile.Open(
                    destino, System.IO.Compression.ZipArchiveMode.Create))
                {
                    // A lista de arquivos é fechada de propósito (ver DiagnosticLog.ReportFiles):
                    // friends.json e settings.json moram na mesma pasta e levam os IPs dos
                    // amigos e a senha da sala.
                    foreach (var nome in DiagnosticLog.ReportFiles)
                    {
                        if (CopiarParaZip(zip, nome)) incluidos++;
                    }
                }

                if (incluidos == 0)
                {
                    System.Windows.MessageBox.Show(
                        "Ainda não há nada registrado para enviar. Faça uma transmissão, reproduza o " +
                        "problema e gere o relatório de novo.",
                        "Relatório de diagnóstico", MessageBoxButton.OK, MessageBoxImage.Information);
                    System.IO.File.Delete(destino);
                    return;
                }

                try { Process.Start("explorer.exe", $"/select,\"{destino}\""); } catch { }

                System.Windows.MessageBox.Show(
                    "Relatório salvo na sua Área de Trabalho:\n\n" +
                    System.IO.Path.GetFileName(destino) +
                    "\n\nMande esse arquivo para quem cuida do app.",
                    "Relatório de diagnóstico", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Diagnostico", "Falha ao gerar o relatorio", ex);
                System.Windows.MessageBox.Show(
                    "Não foi possível gerar o relatório:\n\n" + ex.Message,
                    "Relatório de diagnóstico", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// Copia um log para dentro do zip lendo com <c>FileShare.ReadWrite</c>: o app continua
        /// escrevendo nesses arquivos enquanto o relatório é gerado, e o
        /// <c>CreateEntryFromFile</c> falharia no meio se alguém escrevesse na hora errada.
        /// </summary>
        private static bool CopiarParaZip(System.IO.Compression.ZipArchive zip, string nome)
        {
            var origem = AppPaths.GetFilePath(nome);

            try
            {
                if (!System.IO.File.Exists(origem)) return false;

                using var leitura = new System.IO.FileStream(origem, System.IO.FileMode.Open,
                    System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
                using var entrada = zip.CreateEntry(nome).Open();
                leitura.CopyTo(entrada);
                return true;
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Diagnostico", $"Nao foi possivel incluir '{nome}' no relatorio", ex);
                return false;
            }
        }

        /// <summary>Estado do app no instante em que o relatório é gerado.</summary>
        private string DescreverEstadoAtual()
        {
            var noAr = _hostBroadcast?.IsBroadcasting == true;
            return $"evento=relatorio | transmitindo={(noAr ? "sim" : "nao")}" +
                   $" | viewers={_server?.ConnectedClientsCount ?? 0}" +
                   $" | lives abertas={_sessions.Count}" +
                   $" | captura={_hostBroadcast?.ActiveCaptureMode ?? "—"}" +
                   $" | pidExcluido={ResolveExcludedAudioPid()}";
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);

        /// <summary>Marcado na confirmação de fechar: o Radmin sai junto com o app.</summary>
        private bool _closeRadminOnExit;

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // Nunca pergunta quando é a atualização fechando o app para o instalador rodar.
            if (UpdateManager.IsInstallingUpdate)
            {
                base.OnClosing(e);
                return;
            }

            // "Encerrar live" do widget: a escolha do Radmin é a da última confirmação.
            if (_closeRequestedByWidget)
            {
                _closeRadminOnExit = _settings.CloseRadminOnExit && VpnStatusService.IsRunning();
                base.OnClosing(e);
                return;
            }

            // Fechar no meio da live derrubava quem estava assistindo sem aviso nenhum: com
            // gente do outro lado, a confirmação diz quem cai. Sem público, só pergunta se o
            // Radmin está aberto — para oferecer fechá-lo junto. A caixa existe porque o Radmin
            // também serve a outras coisas (jogar com os amigos, por exemplo): fechá-lo sem
            // perguntar derrubaria o jogo.
            var names = _isBroadcasting ? CurrentViewerNames() : new List<string>();
            bool radminOpen = !DemoMode.IsEnabled && VpnStatusService.IsRunning();

            if (names.Count > 0 || radminOpen)
            {
                string title, message, confirmText;
                if (names.Count > 0)
                {
                    string who = names.Count switch
                    {
                        1 => $"{names[0]} está assistindo",
                        <= 3 => $"{string.Join(", ", names.Take(names.Count - 1))} e {names[^1]} estão assistindo",
                        _ => $"{string.Join(", ", names.Take(2))} e mais {names.Count - 2} estão assistindo"
                    };
                    title = names.Count == 1 ? "Encerrar a live para 1 amigo?" : $"Encerrar a live para {names.Count} amigos?";
                    message = $"{who}. Fechar o Stream Live encerra a transmissão para todos.";
                    confirmText = "Encerrar e fechar";
                }
                else
                {
                    title = "Fechar o Stream Live?";
                    message = "Você deixa de aparecer online para os seus amigos.";
                    confirmText = "Fechar";
                }

                bool confirmed;
                if (radminOpen)
                {
                    bool closeRadmin = _settings.CloseRadminOnExit;
                    confirmed = ConfirmDialog.Ask(this, title, message, confirmText,
                        "Fechar o Radmin VPN também", ref closeRadmin);
                    if (confirmed)
                    {
                        _closeRadminOnExit = closeRadmin;
                        if (_settings.CloseRadminOnExit != closeRadmin)
                        {
                            _settings.CloseRadminOnExit = closeRadmin;
                            SettingsService.Save(_settings);
                        }
                    }
                }
                else
                {
                    confirmed = ConfirmDialog.Ask(this, title, message, confirmText);
                }

                if (!confirmed)
                {
                    e.Cancel = true;
                    return;
                }
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            _widgetBridge?.Dispose();
            _tabletRelay?.Dispose();
            _server?.Stop();

            // Depois de derrubar o servidor: quem recebe o aviso sonda e já encontra a porta
            // fechada, então você sai da lista deles na hora. Fora da thread de UI (os awaits
            // voltariam para ela, que está presa aqui) e com teto, para não segurar o fechamento.
            if (_server != null)
            {
                try { Task.Run(NotifyFriendsOfChangeAsync).Wait(TimeSpan.FromMilliseconds(1000)); } catch { }
            }
            _hostBroadcast?.Dispose();
            foreach (var session in _sessions.ToList())
            {
                session.Dispose();
            }
            base.OnClosed(e);

            // Antes do ForceExit, que mata o processo sem esperar ninguém. Com teto: um Radmin
            // travado não segura o fechamento do app.
            if (_closeRadminOnExit) RadminPowerService.ExitRadmin(TimeSpan.FromSeconds(3));

            ForceExit();
        }

        /// <summary>
        /// Encerra o processo sem passar pelo desligamento normal do Windows.
        ///
        /// A captura de áudio por processo deixa uma thread presa para sempre dentro da
        /// ApplicationLoopback.dll — o StartCaptureAsync nunca desenrola, nem depois do
        /// StopCaptureAsync (ver <see cref="ProcessAudioCapturer"/>). É por isso que o
        /// encerramento precisa ser forçado: sem isso o processo fica vivo em segundo plano
        /// depois de a janela fechar.
        ///
        /// O <c>Environment.Exit</c> que fazia esse papel termina em ExitProcess, que chama
        /// o DllMain de descarregamento de cada DLL carregada — inclusive o da
        /// ApplicationLoopback, com a thread dela ainda lá dentro. Daí saía o
        /// <c>SEHException</c> ao fechar com a live ligada, que o handler do App capturava e
        /// transformava num aviso de erro bem na hora de sair.
        ///
        /// O TerminateProcess não chama DllMain nenhum: derruba o processo direto. Medido:
        /// o mesmo teardown termina em 0xC000000D com Environment.Exit e em 0 com este.
        /// Nada se perde — amigos e configurações são gravados de forma síncrona bem antes
        /// daqui.
        /// </summary>
        private static void ForceExit()
        {
            try
            {
                TerminateProcess(GetCurrentProcess(), 0);
            }
            catch
            {
                // Se o P/Invoke falhar, cair no Exit ainda é melhor que deixar o processo vivo.
            }

            Environment.Exit(0);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

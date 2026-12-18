using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace StreamLiveApp;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private static readonly Lazy<string> LogPathLazy = new(() => AppPaths.GetFilePath("error.log"));

    private static string LogPath => LogPathLazy.Value;

    /// <summary>Aberto pelo widget para transmitir: o modal de transmitir abre sozinho.</summary>
    public static bool OpenBroadcastOnStartup { get; private set; }

    /// <summary><c>--demo --tablet</c>: modo tablet ligado com as lives de mentira.</summary>
    public static bool TabletInDemo { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // "--demo": amigos e lives fictícios, sem rede e sem gravar nada. Usado para o vídeo
        // e os prints do README (ver DemoMode).
        if (e.Args.Any(arg => arg.Equals("--demo", StringComparison.OrdinalIgnoreCase)))
            DemoMode.Enable();

        // "--transmitir": o "Iniciar live" do widget da barra com o app fechado. A janela abre
        // já no modal de escolher a tela (ver WidgetBridge).
        OpenBroadcastOnStartup = e.Args.Any(arg => arg.Equals("--transmitir", StringComparison.OrdinalIgnoreCase));

        // "--tablet" (só junto do --demo): liga o modo tablet com as lives desenhadas, para
        // testar o app do tablet sem Radmin nem amigo (ver TabletRelay).
        TabletInDemo = DemoMode.IsEnabled && e.Args.Any(arg => arg.Equals("--tablet", StringComparison.OrdinalIgnoreCase));

        // Primeira linha da sessão no diagnóstico: versão, build do Windows, GPU e dispositivo
        // de áudio. Sem esse cabeçalho, um log recebido de um amigo não diz nem em que máquina
        // foi gerado — e é justamente o build do Windows que decide metade do comportamento
        // da captura de áudio.
        DiagnosticLog.Session("evento=abertura do app");

        // Sem isso, uma exceção na thread de UI fecha a janela em silêncio e deixa o
        // processo vivo em segundo plano — o usuário só vê o app "sumir".
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            Log("AppDomain", args.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            Log("Task", args.Exception);
            args.SetObserved();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("Dispatcher", e.Exception);

        System.Windows.MessageBox.Show(
            "Ocorreu um erro inesperado, mas o app continua funcionando.\n\n" +
            e.Exception.Message + "\n\nDetalhes em:\n" + LogPath,
            "Erro", MessageBoxButton.OK, MessageBoxImage.Warning);

        // Mantém o app de pé: o erro não deve derrubar a transmissão nem as lives abertas.
        e.Handled = true;
    }

    /// <summary>
    /// Fechar uma conexao cancela recepcoes pendentes: o socket lanca 995 (operacao abortada).
    /// E esperado ao encerrar uma live e so polui o log.
    /// </summary>
    private static bool IsExpectedSocketAbort(Exception ex)
    {
        foreach (var inner in Flatten(ex))
        {
            if (inner is System.Net.Sockets.SocketException se && se.ErrorCode == 995) return true;
        }
        return false;
    }

    private static System.Collections.Generic.IEnumerable<Exception> Flatten(Exception? ex)
    {
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.Flatten().InnerExceptions) yield return inner;
            yield break;
        }

        while (ex != null) { yield return ex; ex = ex.InnerException; }
    }

    private static void Log(string origin, Exception? ex)
    {
        if (ex == null) return;
        if (IsExpectedSocketAbort(ex)) return;

        try
        {
            var logDir = Path.GetDirectoryName(LogPath);
            if (logDir != null) Directory.CreateDirectory(logDir);
            File.AppendAllText(LogPath,
                $"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} [{origin}]{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }

        // Espelhado para o diagnóstico ficar com uma ordem só: separado, o error.log não se
        // ordena com o resto e não dá para dizer o que veio antes do quê.
        DiagnosticLog.Error(origin, "Excecao nao tratada", ex);
    }
}

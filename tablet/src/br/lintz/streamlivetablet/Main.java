package br.lintz.streamlivetablet;

// App do tablet do Stream Live. O PC (Stream Live com "Assistir às lives no tablet" ligado)
// assiste à live do amigo pela Radmin e só repassa o vídeo H.264 e o som PCM para cá, pela
// rede de casa; o tablet decodifica com o chip de vídeo dele. Formato das mensagens:
// src/StreamLiveApp/Network/TabletProtocol.cs no repositório.
import android.app.Activity;
import android.app.AlertDialog;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTrack;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.view.inputmethod.EditorInfo;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicReference;
import org.json.JSONArray;
import org.json.JSONObject;

public class Main extends Activity implements SurfaceHolder.Callback, Decodificador.Ouvinte {
  static final int PORTA = 49310;
  static final String VERSAO = "SLTB1";
  static final int COR_FUNDO = Color.rgb(17, 17, 19), COR_CARD = Color.rgb(30, 30, 34);
  static final int COR_TEXTO = Color.rgb(238, 238, 238), COR_SECUNDARIO = Color.rgb(154, 154, 164);
  static final int COR_AOVIVO = Color.rgb(0, 210, 106), COR_ONLINE = Color.rgb(255, 187, 0), COR_OFFLINE = Color.rgb(74, 74, 82);

  final Handler h = new Handler(Looper.getMainLooper());
  final ExecutorService envio = Executors.newSingleThreadExecutor();
  SharedPreferences pref;

  // telas
  FrameLayout raiz;
  LinearLayout telaLista, itens; TextView tituloPc, aviso; ProgressBar girando;
  FrameLayout telaLive, caixaVideo; SurfaceView video; TextView estadoLive; LinearLayout barraLive; TextView nomeLive;

  // conexão
  volatile Socket socket; volatile DataOutputStream saida; volatile String nomePc;
  volatile long ultimoDado;
  Thread rede;

  // live
  volatile String assistindoIp; String assistindoNome;
  Decodificador decodificador; AudioTrack audio;
  int videoW = 16, videoH = 9;
  AlertDialog dialogoSenha;

  // ───────────────────────────── Ciclo de vida ─────────────────────────────

  @Override protected void onCreate(Bundle b) {
    super.onCreate(b);
    getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
    setVolumeControlStream(AudioManager.STREAM_MUSIC); // botões de volume mexem no som da live
    pref = getSharedPreferences("streamlive", MODE_PRIVATE);
    montarTelas();
    telaCheia();
    decodificador = new Decodificador(this);
    decodificador.start();
    rede = new Thread(this::lacoRede, "rede");
    rede.start();
    // pede a lista a cada 3 s enquanto ela está na tela; e um ping a cada 5 s
    h.postDelayed(new Runnable() { int n = 0; public void run() {
      if (saida != null) {
        if (assistindoIp == null) enviar('L', null);
        if (++n % 2 == 0) enviar('K', null);
      }
      h.postDelayed(this, 2500);
    } }, 2500);
  }

  @Override protected void onDestroy() {
    super.onDestroy();
    decodificador.parar();
    fecharSocket();
    pararAudio();
    rede.interrupt();
  }

  void telaCheia() {
    getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_FULLSCREEN
      | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_LAYOUT_STABLE | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION);
  }
  @Override public void onWindowFocusChanged(boolean f) { super.onWindowFocusChanged(f); if (f) telaCheia(); }

  @Override public void onBackPressed() {
    if (assistindoIp != null) sairDaLive(null);
    else super.onBackPressed();
  }

  // ───────────────────────────── Telas ─────────────────────────────

  int dp(float v) { return (int) TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, getResources().getDisplayMetrics()); }

  TextView texto(String s, float sp, int cor) {
    TextView t = new TextView(this); t.setText(s); t.setTextSize(sp); t.setTextColor(cor); return t;
  }

  void montarTelas() {
    raiz = new FrameLayout(this); raiz.setBackgroundColor(COR_FUNDO);

    // lista de amigos
    telaLista = new LinearLayout(this); telaLista.setOrientation(LinearLayout.VERTICAL);
    telaLista.setPadding(dp(32), dp(28), dp(32), dp(16));
    TextView titulo = texto("Stream Live", 30, COR_TEXTO); titulo.setTypeface(Typeface.DEFAULT_BOLD);
    tituloPc = texto("", 15, COR_SECUNDARIO); tituloPc.setPadding(0, dp(4), 0, dp(20));
    telaLista.addView(titulo); telaLista.addView(tituloPc);

    FrameLayout corpo = new FrameLayout(this);
    ScrollView rolagem = new ScrollView(this);
    itens = new LinearLayout(this); itens.setOrientation(LinearLayout.VERTICAL);
    rolagem.addView(itens);
    LinearLayout estado = new LinearLayout(this); estado.setOrientation(LinearLayout.VERTICAL); estado.setGravity(Gravity.CENTER);
    girando = new ProgressBar(this);
    aviso = texto("", 18, COR_SECUNDARIO); aviso.setGravity(Gravity.CENTER); aviso.setPadding(dp(24), dp(16), dp(24), 0);
    aviso.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
    estado.addView(girando); estado.addView(aviso);
    corpo.addView(rolagem, new FrameLayout.LayoutParams(-1, -1));
    corpo.addView(estado, new FrameLayout.LayoutParams(-1, -1));
    telaLista.addView(corpo, new LinearLayout.LayoutParams(-1, 0, 1));
    raiz.addView(telaLista, new FrameLayout.LayoutParams(-1, -1));

    // live
    telaLive = new FrameLayout(this); telaLive.setBackgroundColor(Color.BLACK);
    caixaVideo = new FrameLayout(this);
    video = new SurfaceView(this); video.getHolder().addCallback(this);
    caixaVideo.addView(video, new FrameLayout.LayoutParams(-1, -1, Gravity.CENTER));
    caixaVideo.addOnLayoutChangeListener((v, l, t, r, bo, ol, ot, or, ob) -> { if (r - l != or - ol || bo - t != ob - ot) encaixar(); });
    telaLive.addView(caixaVideo, new FrameLayout.LayoutParams(-1, -1));

    estadoLive = texto("", 20, COR_TEXTO); estadoLive.setGravity(Gravity.CENTER);
    estadoLive.setPadding(dp(24), dp(14), dp(24), dp(14));
    GradientDrawable fundoEstado = new GradientDrawable(); fundoEstado.setColor(Color.argb(200, 17, 17, 19)); fundoEstado.setCornerRadius(dp(12));
    estadoLive.setBackground(fundoEstado);
    estadoLive.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
    telaLive.addView(estadoLive, new FrameLayout.LayoutParams(-2, -2, Gravity.CENTER));

    barraLive = new LinearLayout(this); barraLive.setGravity(Gravity.CENTER_VERTICAL);
    barraLive.setPadding(dp(16), dp(12), dp(16), dp(12)); barraLive.setBackgroundColor(Color.argb(170, 0, 0, 0));
    Button voltar = new Button(this); voltar.setText("‹  Voltar"); voltar.setTextSize(17); voltar.setAllCaps(false);
    voltar.setContentDescription("Sair da live e voltar à lista");
    voltar.setOnClickListener(v -> sairDaLive(null));
    nomeLive = texto("", 18, COR_TEXTO); nomeLive.setPadding(dp(16), 0, 0, 0);
    barraLive.addView(voltar); barraLive.addView(nomeLive);
    telaLive.addView(barraLive, new FrameLayout.LayoutParams(-1, -2, Gravity.TOP));
    // toque na imagem mostra a barra de voltar por alguns segundos
    telaLive.setOnClickListener(v -> mostrarBarra());
    telaLive.setVisibility(View.GONE);
    raiz.addView(telaLive, new FrameLayout.LayoutParams(-1, -1));

    setContentView(raiz);
    mostrarAviso("Procurando o Stream Live no PC...", true);
  }

  final Runnable esconderBarra = () -> barraLive.setVisibility(View.GONE);
  void mostrarBarra() { barraLive.setVisibility(View.VISIBLE); h.removeCallbacks(esconderBarra); h.postDelayed(esconderBarra, 3500); }

  void mostrarAviso(String s, boolean carregando) {
    aviso.setText(s); aviso.setVisibility(s == null ? View.GONE : View.VISIBLE);
    girando.setVisibility(carregando ? View.VISIBLE : View.GONE);
  }

  // Lista que veio do PC. Só quem está ao vivo dá para tocar.
  void mostrarLista(String json) {
    try {
      JSONArray a = new JSONArray(json);
      itens.removeAllViews();
      int aoVivo = 0;
      for (int i = 0; i < a.length(); i++) {
        JSONObject o = a.getJSONObject(i);
        boolean vivo = o.optBoolean("aoVivo"), online = o.optBoolean("online");
        if (vivo) aoVivo++;
        itens.addView(linhaAmigo(o.optString("nome"), o.optString("ip"), vivo, online));
      }
      if (a.length() == 0) mostrarAviso("A lista de amigos do PC está vazia.\nAdicione amigos no Stream Live do PC.", false);
      else if (aoVivo == 0) mostrarAviso("Ninguém está em live agora.\nA lista se atualiza sozinha.", false);
      else mostrarAviso(null, false);
      // com aviso de "ninguém em live", a lista fica embaixo dele, apagada
      itens.setAlpha(aoVivo == 0 ? 0.35f : 1f);
    } catch (Exception e) { }
  }

  View linhaAmigo(String nome, String ip, boolean vivo, boolean online) {
    LinearLayout l = new LinearLayout(this); l.setGravity(Gravity.CENTER_VERTICAL);
    l.setPadding(dp(20), dp(18), dp(20), dp(18));
    GradientDrawable fundo = new GradientDrawable(); fundo.setColor(COR_CARD); fundo.setCornerRadius(dp(14));
    l.setBackground(fundo);
    View bolinha = new View(this);
    GradientDrawable bd = new GradientDrawable(); bd.setShape(GradientDrawable.OVAL);
    bd.setColor(vivo ? COR_AOVIVO : online ? COR_ONLINE : COR_OFFLINE); bolinha.setBackground(bd);
    l.addView(bolinha, new LinearLayout.LayoutParams(dp(14), dp(14)));
    LinearLayout textos = new LinearLayout(this); textos.setOrientation(LinearLayout.VERTICAL); textos.setPadding(dp(18), 0, 0, 0);
    TextView n = texto(nome, 21, COR_TEXTO); n.setSingleLine(true); n.setEllipsize(android.text.TextUtils.TruncateAt.END);
    String sub = vivo ? "Ao vivo — toque para assistir" : online ? "Online, sem transmitir" : "Offline";
    textos.addView(n); textos.addView(texto(sub, 14, vivo ? COR_AOVIVO : COR_SECUNDARIO));
    l.addView(textos, new LinearLayout.LayoutParams(0, -2, 1));
    if (vivo) {
      TextView play = texto("▶", 24, COR_AOVIVO); l.addView(play);
      l.setClickable(true); l.setFocusable(true);
      l.setContentDescription(nome + ", ao vivo. Toque para assistir");
      l.setOnClickListener(v -> entrarNaLive(ip, nome));
    } else {
      l.setContentDescription(nome + ", " + sub);
      l.setAlpha(online ? 0.85f : 0.55f);
    }
    LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(-1, -2); lp.bottomMargin = dp(12);
    l.setLayoutParams(lp);
    return l;
  }

  // ───────────────────────────── Live ─────────────────────────────

  void entrarNaLive(String ip, String nome) {
    assistindoIp = ip; assistindoNome = nome;
    nomeLive.setText(nome);
    estadoLive.setText("Conectando na live de " + nome + "...");
    estadoLive.setVisibility(View.VISIBLE);
    telaLista.setVisibility(View.GONE); telaLive.setVisibility(View.VISIBLE);
    mostrarBarra();
    decodificador.recomecar();
    enviar('W', ip);
  }

  void sairDaLive(String motivo) {
    if (assistindoIp == null) return;
    assistindoIp = null;
    if (dialogoSenha != null) { dialogoSenha.dismiss(); dialogoSenha = null; }
    enviar('S', null);
    decodificador.recomecar();
    pararAudio();
    telaLive.setVisibility(View.GONE); telaLista.setVisibility(View.VISIBLE);
    if (motivo != null) mostrarAviso(motivo, false);
    enviar('L', null);
  }

  void mostrarEstado(String json) {
    try {
      JSONObject o = new JSONObject(json);
      String estado = o.optString("estado"), t = o.optString("texto");
      if (estado.equals("aovivo")) { estadoLive.setVisibility(View.GONE); return; }
      if (t.isEmpty()) t = estado.equals("instavel") ? "Sinal instável..." : estado.equals("reconectando") ? "Reconectando..." : "Conectando...";
      if (estado.equals("perdida")) t = t + "\nToque em Voltar e tente de novo.";
      estadoLive.setText(t); estadoLive.setVisibility(View.VISIBLE);
    } catch (Exception e) { }
  }

  void pedirSenha(boolean errou) {
    if (assistindoIp == null || dialogoSenha != null) return;
    EditText campo = new EditText(this);
    campo.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
    campo.setHint("Senha da sala"); campo.setImeOptions(EditorInfo.IME_ACTION_DONE); campo.setSingleLine(true);
    FrameLayout margem = new FrameLayout(this); margem.setPadding(dp(24), dp(8), dp(24), 0); margem.addView(campo);
    dialogoSenha = new AlertDialog.Builder(this)
      .setTitle(assistindoNome + " pôs senha na live")
      .setMessage(errou ? "Senha incorreta. Tente de novo." : "Digite a senha para assistir.")
      .setView(margem)
      .setPositiveButton("Entrar", (d, w) -> { dialogoSenha = null; enviar('P', campo.getText().toString()); })
      .setNegativeButton("Cancelar", (d, w) -> { dialogoSenha = null; sairDaLive(null); })
      .setCancelable(false)
      .create();
    campo.setOnEditorActionListener((v, a, e) -> { if (a == EditorInfo.IME_ACTION_DONE) { dialogoSenha.getButton(AlertDialog.BUTTON_POSITIVE).performClick(); return true; } return false; });
    dialogoSenha.show();
    campo.requestFocus();
  }

  // Imagem inteira na tela, sem esticar: o que sobra fica preto (como no player do PC).
  void encaixar() {
    int cw = caixaVideo.getWidth(), ch = caixaVideo.getHeight();
    if (cw == 0 || ch == 0) return;
    int w = cw, hh = (int) ((long) cw * videoH / videoW);
    if (hh > ch) { hh = ch; w = (int) ((long) ch * videoW / videoH); }
    video.setLayoutParams(new FrameLayout.LayoutParams(w, hh, Gravity.CENTER));
  }

  @Override public void tamanho(int w, int hh) { h.post(() -> { videoW = Math.max(1, w); videoH = Math.max(1, hh); encaixar(); }); }
  @Override public void quadro() { }
  @Override public void precisaRecomecar() { String ip = assistindoIp; if (ip != null) enviar('W', ip); }

  @Override public void surfaceCreated(SurfaceHolder s) {
    decodificador.definirSurface(s.getSurface());
    // voltou de segundo plano no meio da live: o decoder é novo e precisa de um IDR
    String ip = assistindoIp; if (ip != null) enviar('W', ip);
  }
  @Override public void surfaceChanged(SurfaceHolder s, int f, int w, int hh) { }
  @Override public void surfaceDestroyed(SurfaceHolder s) { decodificador.definirSurface(null); }

  // Som: buffer curto (~150 ms) e escrita que não espera. Se a rede entregar em rajada, o
  // excesso é jogado fora em vez de acumular atraso — o som fica colado na imagem.
  void tocar(byte[] pcm) {
    AudioTrack a = audio;
    if (a == null) {
      int min = AudioTrack.getMinBufferSize(44100, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT);
      a = new AudioTrack.Builder()
        .setAudioAttributes(new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).build())
        .setAudioFormat(new AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(44100).setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build())
        .setBufferSizeInBytes(Math.max(min, 44100 * 4 * 150 / 1000))
        .setTransferMode(AudioTrack.MODE_STREAM)
        .build();
      a.play();
      audio = a;
    }
    a.write(pcm, 0, pcm.length, AudioTrack.WRITE_NON_BLOCKING);
  }

  void pararAudio() {
    AudioTrack a = audio; audio = null;
    if (a != null) { try { a.pause(); a.flush(); a.release(); } catch (Exception e) { } }
  }

  // ───────────────────────────── Rede ─────────────────────────────

  void enviar(char tipo, String conteudo) {
    final byte[] dados = conteudo == null ? new byte[0] : conteudo.getBytes(StandardCharsets.UTF_8);
    envio.execute(() -> {
      DataOutputStream o = saida;
      if (o == null) return;
      try {
        synchronized (o) { o.writeByte(tipo); o.writeInt(dados.length); o.write(dados); o.flush(); }
      } catch (Exception e) { fecharSocket(); }
    });
  }

  void fecharSocket() {
    Socket s = socket; socket = null; saida = null;
    if (s != null) try { s.close(); } catch (Exception e) { }
  }

  // Acha o PC, conversa até cair, e procura de novo. Roda para sempre na thread "rede".
  void lacoRede() {
    while (!Thread.currentThread().isInterrupted()) {
      h.post(() -> { if (assistindoIp == null) { itens.removeAllViews(); tituloPc.setText(""); mostrarAviso("Procurando o Stream Live no PC...", true); } else { estadoLive.setText("Reconectando ao PC..."); estadoLive.setVisibility(View.VISIBLE); } });
      // Primeiro o próprio tablet: com o cabo e "adb reverse tcp:49310 tcp:49310", o PC atende
      // em 127.0.0.1 (é assim que o --demo --tablet é testado). Sem isso, recusa na hora.
      Socket s = conectar("127.0.0.1", 300);
      String ultimo = pref.getString("ip", null);
      if (s == null && ultimo != null) s = conectar(ultimo, 1500);
      if (s == null) s = varrer();
      if (s == null) {
        h.post(() -> { if (assistindoIp == null) mostrarAviso("Não achei o Stream Live no PC.\n\nNo PC: abra o Stream Live → Configurações → marque \"Assistir às lives no tablet\".\nO tablet e o PC precisam estar no mesmo Wi-Fi.\n\nProcurando de novo...", true); });
        try { Thread.sleep(4000); } catch (InterruptedException e) { return; }
        continue;
      }
      String achado = s.getInetAddress().getHostAddress();
      if (!achado.startsWith("127.")) pref.edit().putString("ip", achado).apply();
      conversar(s);
      try { Thread.sleep(800); } catch (InterruptedException e) { return; }
    }
  }

  void conversar(Socket s) {
    try {
      s.setSoTimeout(15000); // sem nada por 15 s (o ping anda a cada 5 s): PC sumiu
      s.setTcpNoDelay(true);
      DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 256 * 1024));
      socket = s;
      saida = new DataOutputStream(new BufferedOutputStream(s.getOutputStream()));
      h.post(() -> {
        tituloPc.setText("Conectado ao PC " + (nomePc == null ? "" : nomePc));
        if (assistindoIp == null) { mostrarAviso("Carregando a lista...", true); enviar('L', null); }
        else { decodificador.recomecar(); enviar('W', assistindoIp); } // voltou no meio da live
      });
      while (true) {
        int tipo = in.readUnsignedByte();
        int n = in.readInt();
        if (n < 0 || n > 4 * 1024 * 1024) break;
        byte[] d = new byte[n]; in.readFully(d);
        ultimoDado = System.currentTimeMillis();
        switch (tipo) {
          case 'v': if (assistindoIp != null) decodificador.enviar(d); break;
          case 'a': if (assistindoIp != null) { try { tocar(d); } catch (Exception x) { } } break;
          case 'l': { String j = new String(d, StandardCharsets.UTF_8); h.post(() -> { if (assistindoIp == null) mostrarLista(j); }); break; }
          case 's': { String j = new String(d, StandardCharsets.UTF_8); h.post(() -> { if (assistindoIp != null) mostrarEstado(j); }); break; }
          case 'p': { boolean errou = n > 0 && d[0] == '1'; h.post(() -> pedirSenha(errou)); break; }
          case 'e': { String t = new String(d, StandardCharsets.UTF_8); h.post(() -> sairDaLive(t)); break; }
          default: break; // 'k' (pong) e o que vier de versão mais nova
        }
      }
    } catch (Exception e) {
      // caiu: o laço procura o PC de novo
    } finally {
      if (socket == s) fecharSocket(); else try { s.close(); } catch (Exception e) { }
    }
  }

  // Conecta e faz o Hello. Devolve o socket já pronto, ou null se ali não é o Stream Live.
  Socket conectar(String ip, int espera) {
    Socket s = new Socket();
    try {
      s.connect(new InetSocketAddress(ip, PORTA), espera);
      s.setSoTimeout(espera * 2);
      DataOutputStream o = new DataOutputStream(s.getOutputStream());
      byte[] v = VERSAO.getBytes(StandardCharsets.UTF_8);
      o.writeByte('H'); o.writeInt(v.length); o.write(v); o.flush();
      DataInputStream in = new DataInputStream(s.getInputStream());
      int tipo = in.readUnsignedByte(); int n = in.readInt();
      if (tipo != 'h' || n < 0 || n > 512) throw new Exception();
      byte[] d = new byte[n]; in.readFully(d);
      String r = new String(d, StandardCharsets.UTF_8);
      if (!r.startsWith(VERSAO)) throw new Exception();
      int barra = r.indexOf('|'); nomePc = barra >= 0 ? r.substring(barra + 1) : null;
      return s;
    } catch (Exception e) {
      try { s.close(); } catch (Exception x) { }
      return null;
    }
  }

  // Testa os 254 endereços de cada rede do tablet ao mesmo tempo (o IP do PC muda quando ele reinicia).
  Socket varrer() {
    List<String> bases = new ArrayList<>();
    try {
      for (NetworkInterface ni : Collections.list(NetworkInterface.getNetworkInterfaces())) {
        if (!ni.isUp() || ni.isLoopback()) continue;
        for (InetAddress ad : Collections.list(ni.getInetAddresses())) {
          if (!(ad instanceof Inet4Address) || !ad.isSiteLocalAddress()) continue;
          String ip = ad.getHostAddress(); String base = ip.substring(0, ip.lastIndexOf('.') + 1);
          if (!bases.contains(base)) bases.add(base);
        }
      }
    } catch (Exception e) { }
    AtomicReference<Socket> achou = new AtomicReference<>();
    ExecutorService ex = Executors.newFixedThreadPool(64);
    for (String base : bases) for (int i = 1; i < 255; i++) {
      final String ip = base + i;
      ex.execute(() -> {
        if (achou.get() != null) return;
        Socket s = conectar(ip, 700);
        if (s != null && !achou.compareAndSet(null, s)) try { s.close(); } catch (Exception e) { }
      });
    }
    ex.shutdown();
    try { ex.awaitTermination(30, TimeUnit.SECONDS); } catch (InterruptedException e) { }
    return achou.get();
  }
}

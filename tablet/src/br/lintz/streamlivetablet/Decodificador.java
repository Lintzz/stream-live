package br.lintz.streamlivetablet;

import android.media.MediaCodec;
import android.media.MediaFormat;
import android.os.Build;
import android.view.Surface;
import java.nio.ByteBuffer;
import java.util.Arrays;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;

// Decodifica o H.264 que o PC repassa, com o decoder de vídeo do próprio tablet (MediaCodec),
// desenhando direto na Surface. Uma thread só: recebe os quadros numa fila e devolve cada
// imagem pronta assim que sai, sem segurar nada (latência baixa vale mais que suavidade aqui).
final class Decodificador extends Thread {
  interface Ouvinte {
    void tamanho(int largura, int altura); // imagem mudou de tamanho: refazer o encaixe na tela
    void quadro();                          // uma imagem foi para a tela
    void precisaRecomecar();                // decoder quebrou: pedir um IDR novo ao PC
  }

  private final LinkedBlockingQueue<byte[]> fila = new LinkedBlockingQueue<>(90);
  private final Object trava = new Object();
  private final Ouvinte ouvinte;
  private final MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
  private volatile boolean rodando = true;
  private volatile boolean recomecar = true;
  private Surface surface;
  private MediaCodec codec;
  private byte[] spsAtual;
  private long ultimoPedido;

  Decodificador(Ouvinte ouvinte) { super("decodificador"); this.ouvinte = ouvinte; }

  // Fila cheia (tablet não dá conta): joga fora o mais antigo. Corrompe a imagem até a
  // próxima varredura do intra-refresh do amigo (menos de 1 s), em vez de atrasar para sempre.
  void enviar(byte[] quadro) {
    if (!fila.offer(quadro)) { fila.poll(); fila.offer(quadro); }
  }

  // Live nova ou tablet que voltou: esquece o que tinha e espera um quadro com SPS.
  void recomecar() { fila.clear(); recomecar = true; }

  void definirSurface(Surface s) {
    synchronized (trava) {
      if (s == null) soltar();
      surface = s;
      recomecar = true;
    }
  }

  void parar() { rodando = false; interrupt(); synchronized (trava) { soltar(); } }

  @Override public void run() {
    while (rodando) {
      byte[] q;
      try { q = fila.poll(15, TimeUnit.MILLISECONDS); } catch (InterruptedException e) { break; }
      synchronized (trava) {
        try {
          if (recomecar) { soltar(); recomecar = false; }
          if (q != null) tratar(q);
          if (codec != null) drenar();
        } catch (Exception e) {
          // Decoder em estado ruim (formato que ele não aceitou, Surface que sumiu): recomeça.
          soltar();
          pedirRecomeco();
        }
      }
    }
  }

  private void tratar(byte[] q) throws Exception {
    byte[][] ps = spsPps(q);
    if (codec == null) {
      if (surface == null || ps == null) return; // sem SPS um decoder zerado não abre nada
      criar(ps);
    } else if (ps != null && !Arrays.equals(ps[0], spsAtual)) {
      // O amigo trocou de tela (outro tamanho): decoder novo com o SPS novo.
      soltar();
      criar(ps);
    }
    int idx = codec.dequeueInputBuffer(30000);
    if (idx < 0) return;
    ByteBuffer b = codec.getInputBuffer(idx);
    if (b == null || q.length > b.capacity()) { codec.queueInputBuffer(idx, 0, 0, 0, 0); return; }
    b.clear(); b.put(q);
    codec.queueInputBuffer(idx, 0, q.length, System.nanoTime() / 1000, 0);
  }

  private void criar(byte[][] ps) throws Exception {
    MediaFormat f = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, 1920, 1080);
    f.setByteBuffer("csd-0", ByteBuffer.wrap(ps[0]));
    f.setByteBuffer("csd-1", ByteBuffer.wrap(ps[1]));
    if (Build.VERSION.SDK_INT >= 30) f.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
    f.setInteger(MediaFormat.KEY_PRIORITY, 0); // tempo real
    codec = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
    codec.configure(f, surface, null, 0);
    codec.start();
    spsAtual = ps[0];
  }

  private void drenar() {
    while (true) {
      int o = codec.dequeueOutputBuffer(info, 0);
      if (o >= 0) {
        codec.releaseOutputBuffer(o, true);
        ouvinte.quadro();
      } else if (o == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
        MediaFormat f = codec.getOutputFormat();
        int w = f.getInteger(MediaFormat.KEY_WIDTH), h = f.getInteger(MediaFormat.KEY_HEIGHT);
        if (f.containsKey("crop-right") && f.containsKey("crop-left")) w = f.getInteger("crop-right") - f.getInteger("crop-left") + 1;
        if (f.containsKey("crop-bottom") && f.containsKey("crop-top")) h = f.getInteger("crop-bottom") - f.getInteger("crop-top") + 1;
        ouvinte.tamanho(w, h);
      } else {
        break;
      }
    }
  }

  private void soltar() {
    if (codec != null) {
      try { codec.stop(); } catch (Exception e) { }
      try { codec.release(); } catch (Exception e) { }
      codec = null;
    }
    spsAtual = null;
  }

  private void pedirRecomeco() {
    long agora = System.currentTimeMillis();
    if (agora - ultimoPedido < 2000) return;
    ultimoPedido = agora;
    ouvinte.precisaRecomecar();
  }

  // SPS (tipo 7) e PPS (tipo 8) do quadro, cada um com o código de início 00 00 00 01 na
  // frente (o formato que o MediaCodec aceita no csd). null se o quadro não traz os dois.
  static byte[][] spsPps(byte[] d) {
    byte[] sps = null, pps = null;
    int i = proximoInicio(d, 0);
    while (i >= 0) {
      int inicioNal = i + 3;
      int fim = proximoInicio(d, inicioNal);
      int fimNal = fim < 0 ? d.length : (fim > 0 && d[fim - 1] == 0 ? fim - 1 : fim);
      if (inicioNal < d.length) {
        int tipo = d[inicioNal] & 0x1F;
        if (tipo == 7 || tipo == 8) {
          byte[] nal = new byte[4 + fimNal - inicioNal];
          nal[3] = 1;
          System.arraycopy(d, inicioNal, nal, 4, fimNal - inicioNal);
          if (tipo == 7) sps = nal; else pps = nal;
        }
      }
      i = fim;
    }
    return sps != null && pps != null ? new byte[][] { sps, pps } : null;
  }

  // Posição do próximo 00 00 01 a partir de 'de' (o 00 extra de 00 00 00 01 fica antes dele).
  private static int proximoInicio(byte[] d, int de) {
    for (int i = de; i + 2 < d.length; i++)
      if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) return i;
    return -1;
  }
}

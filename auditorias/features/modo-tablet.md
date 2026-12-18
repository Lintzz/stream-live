# Modo tablet (assistir às lives no tablet, com o PC só repassando)
Data: 2026-12-17

## Por que
O dono joga na tela principal e quer ver a live dos amigos no tablet (Galaxy Tab S9 FE,
Android 16) sem olhar para a outra tela e sem pesar o PC. O tablet não entra na Radmin (não
existe Radmin para Android) e os amigos não vão instalar outra VPN: o PC faz a ponte.

## O que foi adicionado
- **PC:** opção "Assistir às lives no tablet" em Configurações → Geral (`AppSettings.TabletRelay`,
  desligada de fábrica). Ligada, o `TabletRelay` escuta TCP 49310 na rede de casa.
- O tablet escolhe uma live; o PC abre uma `ViewerSession` com `ForTablet` → `StreamManager`
  com `RelayOnly`: o H.264 sai do `OnVideoFrameReceived` **antes** do decoder, e o PCM sai antes
  da saída de som. Nada é decodificado, desenhado nem tocado no PC.
- O repasse começa num IDR com SPS (`CanRelayStartAt`); tablet novo na mesma live pede IDR
  (`RestartRelay` → `REQUEST_KEYFRAME`). Tablet que cai tem 15 s para voltar à mesma sessão.
- **Tablet:** app `tablet/` (Java puro, sem Gradle, `compilar.sh`): acha o PC sozinho (127.0.0.1
  via adb reverse, último IP, varredura da /24), lista amigos (em live primeiro), abre a live em
  tela cheia com MediaCodec (baixa latência) e AudioTrack (buffer ~150 ms, escrita sem espera).
  Senha da sala pedida no próprio tablet. Gira e divide tela sem recriar o decoder.
- Formato das mensagens em `Network/TabletProtocol.cs`.
- `--demo --tablet`: lives desenhadas, codificadas pelo mesmo encoder, para testar o app do
  tablet sem Radmin nem amigo. Escuta só o loopback (sem aviso do firewall com o .exe de
  desenvolvimento); o tablet chega com `adb reverse tcp:49310 tcp:49310`.

## Decisões
- TCP próprio e não WebRTC/WebSocket até o tablet: entre PC e tablet não há perda a esconder, e
  do lado Android um socket + MediaCodec é muito menos código. Os dois lados são nossos.
- App nativo e não página web (pedido do dono: um ícone, toca e assiste).
- Desligado de fábrica: abre uma porta na rede local, e o app é distribuído para todos os amigos.
- Só um tablet por vez; o segundo derruba o primeiro (é o mesmo tablet voltando).
- O amigo assistido pelo tablet **não** fica marcado como "assistindo" no PC: o clique no card
  abriria uma segunda live na grade.
- Som de teste no `--demo --tablet` é silêncio: quem testa costuma estar jogando com o som do
  tablet no fone.

## Auditorias reaplicadas (só o recorte do que mudou)
| # | Item | Auditoria | Status | Evidência |
|---|---|---|---|---|
| 1 | Porta nova só para a rede de casa | 07-seguranca | ✅ | `IsAllowedClient`: loopback, 10/8, 172.16/12, 192.168/16; Radmin 26/8 recusada (testes) |
| 2 | Tablet não escolhe IP arbitrário para o PC conectar | 07-seguranca | ✅ | `StartWatching` só aceita IP da lista de amigos (`PedidoDeIpForaDaListaNaoConectaEmNada`) |
| 3 | Entrada do socket limitada | 07-seguranca | ✅ | Hello com prazo de 3 s e versão; mensagem ≤ 4 MB; fila de envio com teto e descarte só de mídia |
| 4 | Senha da sala | 07-seguranca | ✅ | Vai do tablet ao PC só na rede de casa; ao amigo continua indo só o HMAC (protocolo v2 intacto) |
| 5 | Estados do app do tablet | 06-interface | ✅ | Procurando / não achou (com o que fazer) / lista vazia / ninguém em live / conectando / instável / perdida / encerrada |
| 6 | Opção no PC | 10-acessibilidade | ✅ | `CheckBox` com texto; status com `LiveAnnouncer` Polite |
| 7 | Tablet | 10-acessibilidade | 🟡 | `contentDescription` nas linhas e no Voltar, live region nos avisos; sem teste com TalkBack |
| 8 | Custo no PC | 11-performance | ✅ | Sem decode, sem bitmap, sem WaveOut; só depacketizar e repassar |
| 9 | Dependência nova | dependencias | ✅ | Nenhuma (PC e tablet) |
| 10 | Segredo no Git | 04-git | ✅ | `tablet/chave.jks` e `tablet/chave.senha` no `.gitignore`; senha gerada por máquina |

## Verificação
- 33 testes novos em `TabletRelayTests` (formato, faixa de IP, início do repasse, lista, estado,
  conversa TCP real: hello, ping, IP fora da lista, versão errada, segundo tablet).
- Suíte inteira verde (396). `FriendStatusServiceTests.ReportsStreamingForAServerThatIsLive`
  falhou uma vez com a suíte carregada e passou nas 5 rodadas seguintes (3 sozinho, 2 na suíte) —
  instabilidade de tempo de um teste que já existia, não desta mudança.
- Teste no tablet de verdade (SM-X510) com `--demo --tablet` + adb reverse: lista, live da Ana
  (vídeo encaixado sem esticar, AudioTrack tocando), voltar, live do Diego, PC fechado no meio
  ("Reconectando ao PC..."), PC reaberto → o tablet voltou sozinho à mesma live.

## Pendências
- **Live real com amigo pelo tablet** (o caminho `ViewerSession.ForTablet` + `RelayOnly` só roda
  com host de verdade; o `--demo` não passa por ele). Medir CPU do PC assistindo pelo tablet.
- Achar o PC pelo Wi-Fi (varredura) só foi exercido no Painel PoE2, de onde veio o código; aqui
  o teste foi pelo cabo.
- A regra de firewall do app instalado é só do perfil Público (a rede de casa desta máquina
  está como Pública, então funciona). Rede marcada como Privada pediria permissão no Windows.

## Versão
`feat` → **menor** (próxima entrega: 2.7.0). Não muda nada para os amigos.

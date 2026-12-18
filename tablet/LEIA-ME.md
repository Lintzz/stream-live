# Stream Live Tablet

App Android que assiste às lives dos amigos pelo PC. O Stream Live do PC (Configurações →
"Assistir às lives no tablet") conecta na live pela Radmin e só repassa o vídeo H.264 e o som
para cá; o tablet decodifica com o chip de vídeo dele. O PC não descomprime nem toca nada.

- Abre e acha o PC sozinho: tenta 127.0.0.1 (cabo com `adb reverse`), o último IP que
  funcionou e, se não, a rede de casa inteira (porta 49310).
- Mostra quem está em live primeiro; toque para assistir. Toque na imagem mostra o Voltar.
- Senha da sala é pedida no tablet. Tela não apaga; volume pelos botões do tablet.
- Se o PC cair, procura de novo e volta para a mesma live.

## Gerar

No Git Bash: `sh tablet/compilar.sh` (sem Gradle; Android SDK em `%LOCALAPPDATA%\Android\Sdk`
com build-tools 36.0.0 e platforms android-36, JDK 17+). Sai `tablet/stream-live-tablet.apk`.

A chave de assinatura (`chave.jks`) e a senha dela (`chave.senha`) são criadas na primeira vez e
ficam **só nesta máquina** (fora do Git). Guarde as duas: com outra chave o tablet recusa
instalar a versão nova por cima.

## Instalar

Tablet no USB com depuração USB ligada:
`adb install -r tablet/stream-live-tablet.apk` (adb em `%LOCALAPPDATA%\Android\Sdk\platform-tools`).

## Testar sem amigo

`StreamLiveApp.exe --demo --tablet` + `adb reverse tcp:49310 tcp:49310`: o tablet lista os
amigos de mentira e abre as lives desenhadas (som em silêncio).

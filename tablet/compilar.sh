#!/bin/sh
# Gera stream-live-tablet.apk sem Gradle: aapt2 + javac + d8 + zipalign + apksigner.
# Rodar no Git Bash nesta pasta. Precisa do Android SDK em %LOCALAPPDATA%\Android\Sdk
# (build-tools 36.0.0, platforms android-36) e de um JDK 17+.
set -e
cd "$(dirname "$0")"
SDK="$LOCALAPPDATA/Android/Sdk"; B="$SDK/build-tools/36.0.0"; JAR="$SDK/platforms/android-36/android.jar"
mkdir -p build/obj build/gen build/res; rm -rf build/obj/* build/gen/*
"$B/aapt2.exe" compile --dir res -o build/res/res.zip
"$B/aapt2.exe" link -I "$JAR" --manifest AndroidManifest.xml -o build/base.apk --java build/gen build/res/res.zip
javac -encoding UTF-8 -source 11 -target 11 -classpath "$JAR" -d build/obj $(find build/gen src -name '*.java') 2>&1 | grep -v "warning: \[options\]" || true
"$B/d8.bat" --release --lib "$JAR" --min-api 26 --output build $(find build/obj -name '*.class')
cp build/base.apk build/sem-assinar.apk
(cd build && jar -uf sem-assinar.apk classes.dex)
"$B/zipalign.exe" -f -p 4 build/sem-assinar.apk build/alinhado.apk

# A chave e a senha dela ficam só nesta máquina (fora do Git: o repositório é público). Sem a
# mesma chave, o tablet recusa instalar a versão nova por cima da antiga.
if [ ! -f chave.senha ]; then
  head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' > chave.senha
fi
SENHA="$(cat chave.senha)"
[ -f chave.jks ] || keytool -genkeypair -keystore chave.jks -alias streamlive -keyalg RSA -keysize 2048 -validity 20000 \
  -storepass "$SENHA" -keypass "$SENHA" -dname "CN=Stream Live Tablet"
"$B/apksigner.bat" sign --ks chave.jks --ks-pass "pass:$SENHA" --key-pass "pass:$SENHA" --out stream-live-tablet.apk build/alinhado.apk
"$B/apksigner.bat" verify stream-live-tablet.apk && echo "APK pronto: tablet/stream-live-tablet.apk"

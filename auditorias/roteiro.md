# Roteiro do projeto
Perfil: B — Pessoal, publicado · Estágio: producao (releases no GitHub) · Atualizado em: 2026-12-20

## Próximo

## Depois
- [ ] `/14-revisao-geral` de novo, depois da release, para fechar em 🟢

## Concluídas
- [x] `/build` — 20/12 (v2.7.0 publicada: modo tablet; o dono testou antes de publicar)
- [x] `/nova-feature` — 17/12 (modo tablet: app Android assiste às lives pelo PC, que só repassa; testado com --demo --tablet; falta live real)
- [x] `/build` — 23/11 (v2.6.3 publicada: reconexão, fim de live fechando sozinho, tela cheia)
- [x] `/build` — 22/11 (v2.6.2 publicada: topo cortado da janela maximizada)
- [x] `/build` — 20/11 (v2.6.1 publicada: travadinhas de áudio da 2.6.0)
- [x] `/build` — 20/11 (v2.6.0 publicada: PiP, Discord no Windows 10, status na hora, atraso de áudio)
- [x] `/build` — 21/10 (v2.5.0 publicada: integração com o widget da barra, Iniciar/Encerrar live e contagem de quem assiste)
- [x] `/build` — 06/10 (v2.4.0 publicada: intra-refresh, teto 5 Mbps, 60/30 fps automático)
- [x] `/nova-feature` — 06/10 (intra-refresh + teto 5 Mbps; live real: perda 0,93% → 0,00%, congelamentos 178 → 2)
- [x] Live real com amiga — 06/10 (tudo funcionando; travadinhas no início por perda de pacote, em investigação)
- [x] `/build` — 06/10 (v2.3.0 publicada: modal de transmitir com miniaturas, card de transmitir, selo AO VIVO)
- [x] `/nova-feature` — 06/10 (card de transmitir na lista, selo AO VIVO na barra de título, janela 1200×760; 280 testes)
- [x] `/nova-feature` — 06/10 (modal de transmitir: tela pela miniatura, ninguém marcado = pública, Trocar tela; 269 testes)
- [x] `/build` — 05/10 (v2.1.0 publicada: ícone novo + Radmin automático)
- [x] `/nova-feature` — 05/10 (ícone novo + Radmin abre na bandeja com o app; entrar na rede pelo app removido; 225 testes)
- [x] `/00-diagnosticar` — 05/10
- [x] `/01-ambiente` — 05/10
- [x] `/02-configurar` — 05/10 (SemVer, CHANGELOG, AppId fixo, smoke do .exe)
- [x] `/build` — 05/10 (v2.0.0 publicada; CI verde)
- [x] `/14-revisao-geral` — 05/10 (🔴 só por falta de live real e CI; sem regressões; docs atualizados)
- [x] `/12-pre-lancamento` — 05/10 (🟡: falta live real e CI verde; prints regravados; PathMap)
- [x] `/11-performance` — 05/10 (sem encode sem público; teto 8 Mbps com 60 fps declarados; prévia só visível)
- [x] `/10-acessibilidade` — 05/10 (12 itens + avisos que nunca apareciam; tudo pelo teclado)
- [x] `/07-seguranca` — 05/10 (A,B,C,D,F,G corrigidos; protocolo v2 → próxima release 2.0.0; E aceito)
- [x] `/06-interface` — 05/10 (7 itens corrigidos; ConfirmDialog e Desfazer como padrão)
- [x] `/04-git` — 05/10 (nenhum segredo; cache do LFS no CI)
- [x] `dependencias` — 05/10 (SIPSorcery 10 + FFmpeg 8.1; 0 vulnerabilidades; falta teste de live real)

## Não se aplicam neste projeto
- `/03-desenvolver` — projeto já existe; o novo segue pela `/nova-feature` (ícone, ajustes de desempenho)
- `/05-conversao` — não há site nem landing page
- `/08-lgpd` — os IPs dos amigos ficam só no PC de cada um; nada vai para o desenvolvedor
- `/09-seo` — não há site
- `/13-dominio` — não há domínio
- `banco` — não há banco
- `/projeto-limpo` — não é entrega para cliente

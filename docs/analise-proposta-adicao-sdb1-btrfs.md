# Análise e proposta de solução: adicionar `/dev/sdb1` ao filesystem Btrfs

**Data:** 2026-12-01
**Ambiente:** Manjaro Linux (kernel `7.3.4-3-MANJARO`), `btrfs-progs v7.3`, usuário `wilsons` (`sudo` exige senha)
**Escopo:** análise e proposta de solução. **Nenhuma alteração foi aplicada ao sistema** — todos os comandos executados foram somente leitura.
**Atualização (2026-12-01):** o usuário já copiou os arquivos de `/mnt/Projetos` para `/mnt/Dados/Projetos/`; a cópia foi verificada neste documento (seção 2.5) e as etapas foram ajustadas. O Btrfs também passou de 79,66 MiB para 3,60 GiB livres.

## 1. Sumário executivo

O filesystem Btrfs que sustenta `/` e `/home` está **próximo do limite**: 97,07 GiB alocados de 97,07 GiB disponíveis, com **3,60 GiB livres** no momento (o diagnóstico inicial registrara apenas 79,66 MiB) e `Data, single` em **96,13%** de uso. A folga melhorou, mas ainda é apertada para um rebalanceamento.

A partição `/dev/sdb1` (125,9 GiB, NTFS, rótulo `Projetos`) contém **66,6 GiB de dados**, está montada em `/mnt/Projetos` pelo `bigmount.service` do BigLinux e **não** está no `/etc/fstab`. Ela pode ser adicionada ao Btrfs, mas isso exige apagar o NTFS e **não traz redundância**, pois `sdb1` e `sdb4` são partições do **mesmo SSD físico** (`TEAM T253LE240G`, 223,6 GB).

**Os arquivos já foram copiados para `/mnt/Dados/Projetos/` e a verificação (seção 2.5) confirmou a integridade estrutural da cópia.** Resta a validação final por checksum antes de gravar sobre `sdb1`. A proposta abaixo executa a inclusão de forma segura: validação como root, folga de espaço, validação da cópia, limpeza da assinatura NTFS, `btrfs device add`, rebalanceamento progressivo, recriação de um subvolume `@projetos` e persistência da montagem. São apresentadas também alternativas — em especial o uso de um **disco físico distinto**, que é a única forma de obter tolerância real a falha.

## 2. Diagnóstico do estado atual

### 2.1 Discos e partições envolvidos

| Dispositivo | Tamanho | Tipo | Estado / montagem |
|---|---:|---|---|
| `sdb` (TEAM T253LE240G, SSD 223,6G, SATA, `ROTA=0`) | 223,6G | disk | Contém `sdb1` e `sdb4` — **mesmo domínio de falha** |
| `sdb1` | 125,9 GiB | NTFS, `LABEL="Projetos"`, PARTUUID `5cd14fc0-…` | Montado em `/mnt/Projetos` via `fuseblk` (`bigmount`) |
| `sdb2` | 300M | vfat | `/boot/efi` |
| `sdb3` | 300M | swap | swap |
| `sdb4` | 97,1 GiB | Btrfs, UUID `144a192e-…` | `/`, `/home`, `/swapfile` (subvolumes) |

Dados de `/mnt/Projetos` (`df -B1`): **135.198.142.464 bytes** no total, **71.473.266.688 bytes usados** (~66,6 GiB), **63.724.875.776 bytes livres** (~59,3 GiB), 53% de uso, 11 entradas no nível superior.

### 2.2 Estado do Btrfs em `/dev/sdb4`

Comando `btrfs filesystem usage /` (visão do kernel):

| Métrica | Valor |
|---|---:|
| Tamanho do dispositivo | 97,07 GiB |
| Alocado | 97,07 GiB |
| Não alocado | **1,00 MiB** |
| Usado | 92,85 GiB (antes: 96,45 GiB) |
| Livre (estimado / statfs) | **3,60 GiB** (antes: 79,66 MiB) |
| `Data, single` | 93,12 GiB total / 89,51 GiB usados (96,13%) |
| `Metadata, DUP` | 1,95 GiB total / 1,67 GiB usados (85,85%) |
| `System, DUP` | 32,00 MiB / 16 KiB usados |

Os valores "antes" são os do primeiro diagnóstico desta sessão; houve liberação de aproximadamente 3,5 GiB entre as duas medições. `btrfs device stats /` reporta **zero** erros de leitura, escrita, flush, corrupção e geração para `/dev/sdb4`.

Montagens ativas (subvolumes):

```
/dev/sdb4 /         btrfs rw,noatime,compress-force=zstd:3,ssd,discard=async,space_cache=v2,subvolid=256,subvol=/@
/dev/sdb4 /home     btrfs ... subvolid=257,subvol=/@home
/dev/sdb4 /swapfile btrfs ... subvolid=258,subvol=/@swapfile
/dev/sdb1 /mnt/Projetos fuseblk rw,nosuid,nodev,noatime,user_id=0,group_id=0,allow_other,blksize=4096
```

`/etc/fstab` contém apenas EFI, swap e os subvolumes do Btrfs (`UUID=144a192e-…`). `/dev/sdb1` **não** possui entrada: é montado automaticamente por `bigmount.service` (`ExecStart=/usr/bin/bigmount`), que monta partições NTFS/FAT pelo rótulo usando `lowntfs-3g`.

### 2.3 Espaço livre em outros dispositivos (opções de staging/alternativa)

| Montagem | Dispositivo | Total | Livre |
|---|---|---:|---:|
| `/mnt/Dados` | `sdc1` (HDD 2,7T) | 2,8T | **511,5 GiB** (549.226.614.784 bytes; já inclui a cópia de 66 GiB) |
| `/mnt/sda8` | `sda8` (SSD Kingston, outro disco físico) | 111G | 95G |
| `/mnt/sda7` | `sda7` (mesmo SSD Kingston) | 110G | 71G |
| `/mnt/sda12` | `sda12` (mesmo SSD Kingston) | 65G | 51G |
| `sdd1`, `sde1` | HDDs USB 931G | 931G cada | não montados |

### 2.4 Observação sobre o aviso `MISSING`

`btrfs filesystem show` (executado como usuário comum) imprime:

```
Total devices 1 FS bytes used 94.75GiB
devid 1 size 0 used 0 path /dev/sdb4 MISSING
```

Porém `btrfs filesystem usage /` informa `Device missing: 0.00B` e `btrfs subvolume list /` falha com `Operation not permitted`. Isso indica **artefato de permissão** do `btrfs-progs` ao tentar ler o dispositivo diretamente; a visão do kernel é a confiável. Ainda assim, a Etapa 0 confirma isso como root antes de qualquer ação. Se o dispositivo estiver realmente ausente, o procedimento é outro (adicionar substituto e remover o `missing`) e **não** deve ser confundido com este.

### 2.5 Cópia dos dados já realizada

O usuário copiou os arquivos para **`/mnt/Dados/Projetos/`** (ctime da raiz da cópia: 2026-12-01 09:20; diretório `Work` atualizado às 10:20). Verificação executada nesta sessão:

| Verificação | Origem `/mnt/Projetos` | Cópia `/mnt/Dados/Projetos` | Resultado |
|---|---:|---:|---|
| Tamanho | 71.473.266.688 bytes (~66,6 GiB) | `du -sh` = 66G | Consistente |
| Entradas (recursivo) | 458.499 | 458.432 | Diferença de 67 — explicada abaixo |
| `$RECYCLE.BIN` + `System Volume Information` | 65 entradas + 2 diretórios | não copiados | **67 itens**, exatamente a diferença |
| Contagem por diretório (`Aulas`, `CursorAI`, `Estudo`, `GitHub`, `linkdein`, `Portifolios`, `repos`, `VS2026`, `Work`) | — | — | **Todos iguais** |
| `sha256sum` de amostras (`GitHub/README.md`, `Aulas/Cursos_Online.bat`) | — | — | **OK** |

Conclusão: os diretórios de usuário foram integralmente copiados; apenas metadados do Windows foram deixados de fora. Ainda assim, antes do `wipefs` recomenda-se a validação definitiva com `rsync -aHAX --dry-run --checksum` (seção 2.5/Etapa 2), que lê os 66,6 GiB na origem e na cópia.

## 3. Riscos e pontos críticos

1. **Perda de dados em `/mnt/Projetos`:** adicionar `sdb1` ao Btrfs reescreve o superbloco da partição; os 66,6 GiB atuais deixam de existir. A cópia em `/mnt/Dados/Projetos` já existe e passou na verificação estrutural (2.5), mas a validação final por checksum completo ainda é recomendada antes do `wipefs`.
2. **Sem redundância real:** `sdb1` e `sdb4` estão no mesmo SSD. Uma falha do dispositivo leva os dois "dispositivos" do Btrfs de uma vez. O perfil `Metadata, DUP` passa a ter as duas cópias no mesmo disco — **falsa sensação de segurança**.
3. **Capacidade não se soma a outro disco:** o ganho é de ~126 GiB dentro do mesmo SSD; não protege contra falha nem contra desgaste do disco.
4. **Btrfs próximo do limite:** ainda com 1 MiB não alocado, agora há 3,60 GiB livres (antes 79 MiB). Operações básicas já são viáveis, mas o balanceamento da Etapa 5 continua sensível a `ENOSPC`; buscar mais alguns GiB de folga.
5. **Automount conflitante:** o `bigmount` verifica se `/dev/sdb1` aparece em `/proc/mounts`; após virar membro Btrfs, ele pode tentar montá-lo novamente em `/mnt/sdb1` ou sobre `/mnt/Projetos`, causando montagem dupla.
6. **Acesso Windows perdido:** a máquina tem partições NTFS do Windows (`sda3`, `sda4`); após a conversão, esses dados não serão lidos nativamente pelo Windows (salvo driver de terceiros).
7. **Ponto de não retorno:** `wipefs`/`btrfs device add` sobre `sdb1`. Antes disso, tudo é reversível; depois, somente via backup.
8. **Privilégio:** é necessário shell root; `sudo` do usuário atual exige senha.

## 4. Objetivos e fora do escopo

### Objetivos

- Aumentar a capacidade do Btrfs de `/` e `/home` usando `/dev/sdb1`.
- Preservar integralmente os dados atuais de `/mnt/Projetos`.
- Manter a montagem de `/mnt/Projetos` persistente e estável após a conversão.
- Deixar o filesystem consistente, com scrub e monitoramento de erros.

### Fora do escopo inicial

- Alterar o esquema de partições do Windows em `sda`.
- Converter dados para perfis RAID (`raid1`/`raid0`) sem decisão explícita do usuário.
- Modificar configuração de rede, autenticação ou qualquer código do repositório.
- Aplicar alterações no sistema nesta sessão (documento é apenas proposta).

## 5. Solução proposta

### Visão geral

```
[root Btrfs 97 GiB, 100% cheio]  +  [sdb1 NTFS 126 GiB com 66,6 GiB de dados]
        │                                   │
        │ 1) liberar espaço                  │ 2) backup verificado em /mnt/Dados
        │                                   │ 3) umount + wipefs
        └─────────── 4) btrfs device add ────┘
                           │
                5) balance progressivo
                           │
                6) subvolume @projetos + restauração
                           │
                7) fstab + ajuste do bigmount
                           │
                8) scrub + validação
```

Resultado esperado: filesystem com **2 dispositivos**, ~223 GiB brutos, `Data, single` (capacidade somada, sem espelhamento) e `Metadata, DUP` mantido.

### Etapa 0 — verificação como root

```bash
sudo btrfs filesystem show
sudo btrfs filesystem usage / | grep -i missing
sudo btrfs device stats /
sudo btrfs subvolume list /
sudo findmnt -T / -o SOURCE,FSTYPE,OPTIONS
sudo lsblk -f /dev/sdb
```

Critérios de aceite: `Device missing: 0.00B`, nenhum erro em `device stats`, subvolumes `@`, `@home`, `@swapfile` presentes, PARTUUID de `sdb1` conferido antes de qualquer gravação.

### Etapa 1 — aliviar o espaço do Btrfs (pré-requisito)

**Status:** já houve liberação de espaço (de 79,66 MiB para 3,60 GiB livres). Recomenda-se ampliar a folga para ~5–10 GiB antes do balanceamento, que é a etapa mais sensível ao `ENOSPC`. Exemplos, com avaliação prévia:

```bash
df -h / /home
sudo journalctl --vacuum-size=200M
sudo pacman -Scc            # remove todo o cache de pacotes — avaliar impacto
sudo timeshift --list       # remover snapshots antigos individualmente, com cuidado
```

Se não houver espaço suficiente, mover temporariamente caches/dados não críticos para `/mnt/Dados` (511,5 GiB livres). **Não** usar `/dev/sdb1` como destino temporário — ele será apagado.

### Etapa 2 — cópia já existente: validação final

A cópia em `/mnt/Dados/Projetos/` **já foi feita pelo usuário** e passou na verificação estrutural e por amostragem (seção 2.5). Não é necessário copiar novamente. Falta apenas a validação definitiva por conteúdo antes de destruir a origem:

```bash
# Não deve listar diferenças além de $RECYCLE.BIN e System Volume Information
rsync -aHAX --dry-run --checksum --itemize-changes \
  /mnt/Projetos/ /mnt/Dados/Projetos/ | head -50

# Conferência rápida de tamanho e contagem
du -sh /mnt/Dados/Projetos
find /mnt/Dados/Projetos -mindepth 1 | wc -l
```

A validação com `--checksum` lê os 66,6 GiB novamente e pode demorar; é o preço para considerar a cópia confiável. Como os metadados do Windows não foram copiados, a única diferença esperada são `$RECYCLE.BIN` e `System Volume Information`. Manter `/mnt/Dados/Projetos` **até** o scrub final passar.

### Etapa 3 — desmontar e preparar `/dev/sdb1`

```bash
sudo umount /mnt/Projetos
findmnt /mnt/Projetos || echo "desmontado com sucesso"

# Confirmação final do alvo antes de destruir a assinatura
sudo lsblk -f /dev/sdb1
sudo blkid /dev/sdb1

sudo wipefs -a /dev/sdb1
```

Conferir o **PARTUUID** `5cd14fc0-bb6b-46a0-879f-16b597896387` imediatamente antes do `wipefs` para evitar gravar no dispositivo errado.

### Etapa 4 — adicionar o dispositivo ao Btrfs

```bash
sudo btrfs device add /dev/sdb1 /
sudo btrfs filesystem show --mounted
sudo btrfs filesystem usage /
```

Esperado: `Total devices 2`, soma dos dispositivos próxima de **223 GiB**. O UUID do filesystem permanece `144a192e-…`.

### Etapa 5 — rebalanceamento progressivo

```bash
sudo btrfs balance start -dusage=10 /
sudo btrfs balance status /
# Se necessário, ampliar gradualmente:
sudo btrfs balance start -dusage=25 /
```

Evitar um balanceamento completo de uma vez enquanto o filesystem estava a 99,9%: começar com chunks pouco utilizados. Novos chunks já são alocados automaticamente no dispositivo recém-adicionado. Manter `Metadata, DUP` — não converter para `raid1` (isso reduziria a capacidade util à metade e ainda seria o mesmo disco).

### Etapa 6 — subvolume `@projetos` e restauração

```bash
sudo mkdir -p /mnt/btrfs-root
sudo mount -o subvolid=5,compress-force=zstd:3,ssd,discard=async \
  /dev/sdb4 /mnt/btrfs-root

sudo btrfs subvolume create /mnt/btrfs-root/@projetos
sudo rsync -aHAX --numeric-ids --info=progress2 \
  /mnt/Dados/Projetos/ /mnt/btrfs-root/@projetos/

sudo umount /mnt/btrfs-root
```

### Etapa 7 — persistência da montagem e ajuste do `bigmount`

Adicionar ao `/etc/fstab` (uma linha):

```
UUID=144a192e-221b-47fa-aeb8-6e9fc270c3a4  /mnt/Projetos  btrfs  subvol=@projetos,defaults,noatime,compress-force=zstd:3,ssd,discard=async,space_cache=v2  0  0
```

```bash
sudo mkdir -p /mnt/Projetos
sudo mount -a
findmnt /mnt/Projetos
```

Para impedir que o `bigmount` tente montar o membro Btrfs diretamente, três opções:

| Opção | Efeito | Recomendação |
|---|---|---|
| Regra udev pontual (abaixo) | Marca apenas `sdb1` como `HintIgnore`, o `bigmount` ignora o dispositivo | **Recomendado** |
| `sudo touch /etc/bigmountall-no` | Desativa o automount de **todas** as partições | Somente se o usuário aceitar gerenciar tudo via fstab |
| Não fazer nada | Risco de montagem dupla/second mount em `/mnt/sdb1` | Não recomendado |

Regra pontual — `/etc/udev/rules.d/99-ignorar-membro-btrfs.rules`:

```
SUBSYSTEM=="block", ENV{ID_PART_ENTRY_UUID}=="5cd14fc0-bb6b-46a0-879f-16b597896387", ENV{UDISKS_IGNORE}="1"
```

```bash
sudo udevadm control --reload-rules
sudo udevadm trigger --subsystem-match=block
udisksctl info -b /dev/sdb1 | grep -i hintignore
```

### Etapa 8 — validação final

```bash
sudo btrfs filesystem usage /
sudo btrfs filesystem df /
sudo btrfs device stats /
sudo btrfs scrub start /
sudo btrfs scrub status /
df -h / /home /mnt/Projetos
findmnt -T / -o SOURCE,FSTYPE,OPTIONS
findmnt /mnt/Projetos
```

Critérios de aceite: dois dispositivos ativos, sem erros em `device stats`, scrub sem corrupção, `/mnt/Projetos` montado via `subvol=@projetos`, contagem/tamanho dos arquivos restaurados igual ao backup, e espaço livre confortável (acima de alguns GiB). Somente após isso remover a cópia em `/mnt/Dados`.

## 6. Alternativas consideradas

### 6.1 Adicionar um disco físico diferente (mais robusto)

Usar `sdd1` ou `sde1` (HDDs USB de 931 GiB, atualmente sem montagem) ou uma partição livre de `sda` (outro SSD físico, `sda8` com 95 GiB livres) como novo dispositivo Btrfs. Vantagem: domínios de falha separados; com `raid1` haveria redundância real. Desvantagens: USB é menos confiável e mais lento; `sda7/sda8/sda12` contêm dados que precisariam ser migrados e analisados antes. Se tolerância a falha é o objetivo, esta é a opção recomendada — mas exigiria que o alvo da adição deixasse de ser `sdb1`.

### 6.2 Mesclar `sdb1` + `sdb4` em uma única partição Btrfs

Recriar a tabela de partições de `sdb` com um único Btrfs de ~223 GiB e restaurar `/`, `/home` e `/mnt/Projetos`. Mais simples de administrar (um dispositivo, sem risco de montagem dupla), porém exige reconstrução completa do sistema e continua no mesmo disco. Útil apenas se houver janela de reinstalação.

### 6.3 Manter `/mnt/Projetos` em NTFS em outro disco

A cópia já está em `/mnt/Dados/Projetos`: continuar usando `sdb1` como NTFS (ou desmontá-lo) e não adicioná-lo ao Btrfs. Não amplia o Btrfs, mas evita o `wipefs` e preserva acesso Windows. Não atende ao objetivo declarado de adicionar a partição ao Btrfs.

### 6.4 Adicionar `sdb1` ao Btrfs (proposta principal)

Atende exatamente ao pedido e resolve a falta de espaço, com custo de migração de dados e **nenhuma redundância**. Recomendado apenas se o objetivo for capacidade e o usuário aceitar o risco de disco único.

## 7. Rollback

| Momento | Ação de reversão |
|---|---|
| Antes de `wipefs` | Nenhuma alteração: desmontar/remontar como antes; a cópia em `/mnt/Dados/Projetos` pode ser descartada se não for mais necessária |
| Após `btrfs device add`, antes da restauração | `sudo btrfs device remove /dev/sdb1 /` (a partição ainda está vazia); volta ao filesystem de 97 GiB |
| Após `wipefs`, mas sem dados gravados | Recriar NTFS: `sudo mkfs.ntfs -f -L Projetos /dev/sdb1`, restaurar de `/mnt/Dados/Projetos/`, remover linha do fstab/regra udev e reiniciar o `bigmount` |
| Após a restauração em `@projetos` | Reversão complexa: remover `@projetos`, recriar NTFS e restaurar a cópia; planejar janela de manutenção |

A cópia em `/mnt/Dados/Projetos` é o único caminho de volta após a Etapa 3 e deve ser preservada até a validação final (a origem em `sdb1` continua intacta enquanto `wipefs` não for executado).

## 8. Checklist de execução

- [ ] Usuário ciente de que `sdb1` e `sdb4` estão no mesmo SSD (sem redundância).
- [ ] Root confirmado: `Device missing: 0.00B`, `device stats` sem erros, PARTUUID conferido.
- [ ] Espaço livre no Btrfs ampliado (atual: 3,60 GiB; meta: ~5–10 GiB antes do balance).
- [ ] Cópia de `/mnt/Projetos` em `/mnt/Dados/Projetos` confirmada (estrutura e amostras OK) e validada por `--checksum` completo.
- [ ] `/mnt/Projetos` desmontado; `wipefs -a /dev/sdb1` executado no dispositivo correto.
- [ ] `btrfs device add /dev/sdb1 /` concluído; `Total devices 2`.
- [ ] Balanceamento progressivo concluído; `btrfs balance status` inativo.
- [ ] Subvolume `@projetos` criado e dados restaurados.
- [ ] Entrada no `/etc/fstab` e regra udev aplicadas; `findmnt` confirma a montagem correta.
- [ ] `btrfs scrub` sem erros; `df -h` mostra espaço confortável.
- [ ] Cópia de staging em `/mnt/Dados` removida **após** todas as validações.

## 9. Referências e comandos de diagnóstico utilizados

Comandos somente leitura executados para este documento:

```bash
lsblk -o NAME,SIZE,TYPE,FSTYPE,MOUNTPOINT,UUID
lsblk -d -o NAME,MODEL,SIZE,ROTA,TRAN
btrfs filesystem show --mounted
btrfs filesystem df /
btrfs filesystem usage /
btrfs device stats /
btrfs subvolume list /
df -h / /home /mnt/Projetos /mnt/Dados /mnt/sda7 /mnt/sda8 /mnt/sda12
df -B1 /mnt/Projetos /mnt/Dados
find /mnt/Projetos -mindepth 1 | wc -l
find /mnt/Dados/Projetos -mindepth 1 | wc -l
du -sh /mnt/Dados/Projetos
stat -c '%z %n' /mnt/Dados/Projetos
blkid /dev/sdb1 /dev/sdb2 /dev/sdb3 /dev/sdb4
grep -E '/dev/sdb4|/dev/sdb1' /proc/mounts
cat /etc/fstab
systemctl cat mnt-Projetos.mount
systemctl status mnt-Projetos.mount --no-pager
cat /etc/systemd/system/multi-user.target.wants/big-mount.service
sed -n '80,220p' /usr/bin/bigmount
btrfs --version
uname -r
```

Documentação relacionada no repositório: `docs/README.md`, `Projetos/README.md`, `docs/diagnostico-rtk-gain.md` (convenções de registro de sessão).

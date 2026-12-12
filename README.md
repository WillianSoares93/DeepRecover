# DeepRecover

Recuperador de arquivos apagados para Windows (interface gráfica, WPF / .NET 8).

## Como compilar no GitHub
1. Crie um repositório e envie todo o conteúdo desta pasta (inclusive `.github/workflows/build.yml`).
2. Aba **Actions** → workflow **Build DeepRecover** (roda sozinho a cada push, ou clique em *Run workflow*).
3. Ao terminar, baixe o artefato **DeepRecover-win-x64** → `DeepRecover.exe` (arquivo único, não precisa instalar .NET).
4. Para publicar como Release: crie uma tag `v1.0.0` e dê push.

## Como usar
Abra o `DeepRecover.exe` (pede administrador), escolha a unidade, clique em **Iniciar varredura**,
marque os arquivos, escolha uma pasta em **outra unidade** e clique em **Recuperar selecionados**.

## O que ele faz
| Sistema de arquivos | Nome e pasta originais | Como |
|---|---|---|
| NTFS | Sim | Lê toda a $MFT, reconstrói caminhos (inclusive pastas apagadas) e usa o $Bitmap para calcular a chance real de recuperação |
| exFAT | Sim | Lê as entradas de diretório apagadas (nome completo preservado) |
| FAT32 | Sim (nome longo); nomes curtos perdem a 1ª letra (`_`) | Lê diretórios; assume arquivo contíguo |
| Qualquer um / RAW | Não | Varredura por assinatura: JPG, PNG, GIF, PDF, ZIP/DOCX/XLSX/PPTX, 7Z, MP4/MOV, BMP, WAV/AVI, SQLite |

Depois de gravar cada arquivo, ele é verificado e reparado quando possível (o original fica como `.original`):
JPEG/GIF/PNG truncados, PDF sem fim, ZIP/Office com diretório central perdido (reconstruído a partir dos cabeçalhos locais).
MP4 é verificado, mas não reparado.

## Limitações (importantes)
- Dados sobrescritos não voltam. A coluna **Chance** indica isso; em **SSD com TRIM** o sistema zera blocos livres e quase nada é recuperável.
- Não há como "consertar" qualquer corrupção: o reparo cobre apenas os casos acima.
- NTFS: arquivos comprimidos/criptografados (EFS) e com listas de atributos muito fragmentadas são ignorados. FAT16/FAT12 não são suportados.
- Arquivos achados por assinatura não têm nome nem pasta originais (essa informação não existe mais no disco).

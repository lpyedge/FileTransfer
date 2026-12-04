# FileTransfer

**FileTransfer** は、YAML 設定のみで動作する小規模なファイル転送 Worker サービスです。
スキャナー出力、バッチ出力、SMB/NAS 共有、業務システム間の単方向ファイル受け渡しに向いています。

言語: [English](README.md) | **日本語** | [繁體中文](README.zh.md)

## 特徴

- YAML-only。`appsettings.json` は意図的に非対応です。
- 複数 rule、複数 source root、複数 target root に対応。
- target mode: `FirstAvailable` / `AllHealthyTargets`。
- ready signal: `StableSize` / `RenameOnly` / `DoneFile`。
- ファイルサイズと最終更新時刻で検証します。
- パス単位の Latest-Wins スケジューリングにより、最新イベントを失わず重複を統合します。
- reconciliation により、監視イベント漏れ、未転送 target、古い target を補修します。
- 動的パスは memory LRU + append-only journal/snapshot で永続化します。
- `skipInitialScan` の既定値は `true` です。起動時の走査で、最終更新時刻が起動前のファイルを `paths.stateDir/<ruleId>/initial-scan-skipped-files.journal` に記録します。journal を残すとスキップ状態が維持され、削除するとそれらのファイルが同期対象になります。
- state/log ディレクトリを設定可能。
- runtime ログは `auto` / `en` / `ja` / `zh-Hant` に対応。
- Windows Service / Linux systemd での運用を想定しています。

## ダウンロード

GitHub Releases から取得してください。

- `FileTransfer-linux-x64.zip`
- `FileTransfer-linux-arm64.zip`
- `FileTransfer-osx-arm64.zip`
- `FileTransfer-win-x64.zip`
- `FileTransfer-win-arm64.zip`
- `checksums.txt`

チェックサム確認例:

```powershell
Get-FileHash .\FileTransfer-win-x64.zip -Algorithm SHA256
```

```bash
sha256sum FileTransfer-linux-x64.zip
# macOS
shasum -a 256 FileTransfer-osx-arm64.zip
```

## ライセンスと商用利用

FileTransfer は [MIT License](LICENSE) です。商用利用も可能です。
直接依存ライブラリについては [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) を参照してください。

## 対応プラットフォーム

| 用途 | 状態 |
|---|---|
| Windows x64 / arm64 service | 対応 |
| Linux x64 / arm64 systemd service | 対応 |
| Apple Silicon 搭載 Mac の CLI | 対応 |
| ソースからビルド | .NET 10 SDK が必要 |
| Release binaries | self-contained。通常は .NET runtime の別途インストール不要 |

## Quick start

`appsettings.yaml` を作成します。

```yaml
version: 2

paths:
  stateDir: ./state
  logDir: ./logs

rules:
  - id: default
    sourceRoots:
      - C:\Inbox
    targetRoots:
      - \\NAS01\Shared
    targetMode: FirstAvailable
    backupDeletedTargetsToTrash: false
    pathRules:
      - matchPattern: ^(?<date>\d{8})[\\/](?<file>.+)$
        targetTemplate: '{date}/{file}'

logging:
  language: auto
  logLevel:
    default: Information
    system: Warning
    microsoft: Warning
  file:
    path: app_{0:yyyyMMdd}.log
    fileSizeLimitBytes: 10485760
    minLevel: Information
```

設定検証:

```bash
FileTransfer --validate --config appsettings.yaml
```

コンソール実行:

```bash
FileTransfer --config appsettings.yaml
```

## 設定リファレンス

最小構成は次の項目です。

- `rules[].id`
- `rules[].sourceRoots`
- `rules[].targetRoots`
- `rules[].pathRules`

完全な注釈付き設定は [`FileTransfer/appsettings.full.yaml`](FileTransfer/appsettings.full.yaml) を参照してください。
追加例は [`examples/`](examples/) にあります。

### runtime path

`paths.stateDir` は各 rule の journal/snapshot 状態を保存し、`paths.stateDir/<ruleId>/...` に配置されます。`paths.logDir` はファイルログを保存します。
未指定時は OS ごとの書き込み可能なアプリケーションデータ領域を使います。

- Windows: `%ProgramData%\FileTransfer\state` / `%ProgramData%\FileTransfer\logs`
- Linux/macOS: `$XDG_STATE_HOME/FileTransfer/...` または `~/.local/state/FileTransfer/...`

初回スキップ journal は `paths.stateDir/<ruleId>/initial-scan-skipped-files.journal` に保存されます。
journal を削除すると、記録されたパスが同期対象になります。

### runtime ログ言語

```yaml
logging:
  language: auto # auto / en / ja / zh-Hant
```

`logging.language` は `logging` セクション配下の `language` オプションを指す dotted path です。
`auto` はサービス実行アカウントの UI culture / locale に従います。
Windows Service や systemd では、現在ログイン中のユーザーの言語と一致しないことがあります。
本番環境では `ja` など明示指定を推奨します。
`RuleId`、`RuntimeId`、`SourcePath`、`TargetPath` などの structured field 名は英語固定です。

### target mode

| Mode | 動作 |
|---|---|
| `FirstAvailable` | 最初に利用可能な target にのみコピーします。 |
| `AllHealthyTargets` | 健全なすべての target にコピーします。復旧した target は reconciliation が補完します。 |

### ready signal

| Mode | 用途 |
|---|---|
| `StableSize` | 既定値。ファイルサイズと更新日時が安定するまで待ちます。 |
| `RenameOnly` | 作成側が一時ファイルを書き、完了後に rename する運用向け。 |
| `DoneFile` | `file.csv.done` のような完了マーカーと、source ファイルの安定確認が必要です。 |

### 検証

`LengthAndTimestamp` では、ファイルサイズが一致し、target の最終更新時刻が source 以上の場合に同期済みと判定します。

### 削除イベントと target 側の一時ファイル

source の削除を反映するには、watcher を有効にして `watchEvents.deleted: true` を設定します。`deleteSourceAfterCopy: true` の場合、source の削除イベントは処理対象外です。
`backupDeletedTargetsToTrash` の既定値は `false` です。既定のままでは削除イベント時に runtime の削除状態だけを整理し、既存の target ファイルはその場に残します。対応する target ファイルを `.trash` へ退避したい場合だけ `true` を明示してください。

コピーは固定長スナップショットを使用し、一意な同階層 `.tmp` staging を検証してから原子的に確定します。source 変更時は旧 generation を取り消します。`OverwriteExisting=false` と `DeleteSourceAfterCopy=true` の併用は無効です。

## Windows Service 登録

PowerShell:

```powershell
New-Item -ItemType Directory -Force "C:\Program Files\FileTransfer"
New-Item -ItemType Directory -Force "C:\ProgramData\FileTransfer"
Copy-Item ".\*" "C:\Program Files\FileTransfer" -Recurse -Force
Copy-Item ".\appsettings.yaml" "C:\ProgramData\FileTransfer\appsettings.yaml" -Force

New-Service `
  -Name "FileTransfer" `
  -DisplayName "FileTransfer" `
  -BinaryPathName '"C:\Program Files\FileTransfer\FileTransfer.exe" --config "C:\ProgramData\FileTransfer\appsettings.yaml"' `
  -StartupType Automatic

Start-Service FileTransfer
Get-Service FileTransfer
```

削除:

```powershell
Stop-Service FileTransfer
sc.exe delete FileTransfer
```

## Linux systemd 登録

```bash
sudo useradd --system --no-create-home --shell /usr/sbin/nologin filetransfer
sudo mkdir -p /opt/filetransfer /etc/filetransfer /var/lib/filetransfer /var/log/filetransfer
sudo chown -R filetransfer:filetransfer /var/lib/filetransfer /var/log/filetransfer
sudo cp -R ./FileTransfer-linux-x64/* /opt/filetransfer/
sudo cp /opt/filetransfer/appsettings.yaml /etc/filetransfer/appsettings.yaml
sudo chown -R root:root /opt/filetransfer /etc/filetransfer
sudo chmod +x /opt/filetransfer/FileTransfer
```

`/etc/systemd/system/filetransfer.service`:

```ini
[Unit]
Description=FileTransfer
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
WorkingDirectory=/opt/filetransfer
ExecStart=/opt/filetransfer/FileTransfer --config /etc/filetransfer/appsettings.yaml
Restart=always
RestartSec=10
User=filetransfer
Group=filetransfer
Environment=DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
Environment=LANG=ja_JP.UTF-8

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl daemon-reload
sudo systemctl enable filetransfer
sudo systemctl start filetransfer
sudo systemctl status filetransfer
journalctl -u filetransfer -f
```

## ソースからビルド

```bash
dotnet restore FileTransfer.sln
dotnet build FileTransfer.sln -c Release
dotnet test --solution FileTransfer.sln -c Release --no-build
```

このリポジトリは `global.json` で Microsoft.Testing.Platform を使用します。CI とローカルの `dotnet test` は .NET 10 ネイティブのテストランナーで実行されます。


### Native AOT の発行

.NET 10 SDK を使用して、対象の OS とアーキテクチャで発行します。Windows では Visual Studio C++ ビルドツール、Linux では Clang と zlib の開発ファイル、macOS では Xcode コマンドラインツールが必要です。

```powershell
dotnet publish FileTransfer/FileTransfer.csproj -c Release -r win-x64 -o publish/win-x64
dotnet publish FileTransfer/FileTransfer.csproj -c Release -r win-arm64 -o publish/win-arm64
```

```bash
dotnet publish FileTransfer/FileTransfer.csproj -c Release -r linux-x64 -o publish/linux-x64
dotnet publish FileTransfer/FileTransfer.csproj -c Release -r linux-arm64 -o publish/linux-arm64
dotnet publish FileTransfer/FileTransfer.csproj -c Release -r osx-arm64 -o publish/osx-arm64
```

実行ファイルと `ja/`、`zh-Hant/` の言語リソースディレクトリを一緒に配置します。既存のインストールを置き換えるときはサービスを停止し、使用中の YAML、状態ディレクトリ、サービスアカウントを引き継ぎます。状態とログの相対パスは実行ファイルのディレクトリを基準に解決します。

## 非目標・制限

- 双方向同期エンジンではありません。
- target root 内の任意の orphan file を削除する機能はありません。
- 複数サービスインスタンス間の分散ロックは提供しません。
- FileSystemWatcher はヒントとして扱い、reconciliation が復旧手段です。
- YAML schema は `version: 2` です。

## 関連ファイル

- [CHANGELOG.md](CHANGELOG.md)
- [SECURITY.md](SECURITY.md)
- [CONTRIBUTING.md](CONTRIBUTING.md)
- [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)

## タイムアウト、一時ファイルの回収、ポーリング

保護対象のファイルシステム操作には `ioTimeoutMs`、`copyStallTimeoutMs`、エンドポイントごとの上限 `maxAbandonedPerEndpoint` が適用されます。タイムアウト後も実行中の操作は上限に含まれます。バックオフ期間が終わると、エンドポイントに対して一度に 1 件の確認操作を許可します。

転送、source の削除、`.trash` への移動、書き込み完了確認の再試行はキューに遅延登録されます。reconciliation の監視処理は、走査の進捗と `reconcileHardTimeoutMs` に基づいて停滞した走査を再開します。

reconciliation が一覧を取得した target ディレクトリでは、ファイル名が `*.<32桁の16進数>.tmp` に一致する未登録の一時ファイルを、経過時間が `tmpMaxAgeMs` を超えた場合に回収します。サービス停止時には、登録済みの一時ファイルを時間制限内で削除できるよう試みます。

`watcher: auto` は、Windows の UNC パスやネットワークドライブ、Linux の SMB/NFS マウントなど、検出したネットワーク上の source をポーリングします。`reconciliationIntervalMs` の指定がない場合、ポーリング専用モードでは 15 秒ごと、watcher を使用する場合は 60 秒ごとに reconciliation が実行されます。

# Progress / IPC E2E

失敗条件: 同名・同セッションの worker を親より先に列挙すると前面化許可先が IPC 所有者と異なる。複数の進捗画面がともに「展開中 - Lhamiel」で、本文にも対象がない。

検証条件:
- 専用パイプ接続の callback は実 server PID を JSON 受信前に返す。同名の別 process が存在しても選択に影響しない。
- callback を指定しない既存 IPC API も送信できる。
- 同名の別親フォルダー、長いパス、複数対象で Title / 本文 / Automation name が対象を識別できる。長パスは最大高さ内で省略し全文 tooltip を持つ。
- 単体取消で別窓の token が取消されず、グループ取消は全対象であると表示される。
- ja_JP / en_US の画面を実際に開き、snapshot JSON と PNG を成果物として保存する。

実 GUI は親が統合 build 後に単独実行する。fixture の settings は専用 root に隔離し実ユーザー設定を参照・変更しない。

実行（統合 Release build 後、単独で実行）:
```powershell
dotnet build scripts/ProgressFocusE2E/Probe.csproj -c Release
$env:LHAMIEL_PROGRESS_TEST_ROOT = '<空の絶対パス>'
# TargetFramework はルート Directory.Build.props から継承するため、出力先も評価結果から得る
$tfm = dotnet msbuild scripts/ProgressFocusE2E/Probe.csproj -getProperty:TargetFramework
& "scripts/ProgressFocusE2E/bin/Release/$tfm/win-x64/Lhamiel.Tests.Unit.exe"
```
同じ root の再利用は拒否する。`--ipc-only` では GUI を開かず、同名 decoy を起動して専用パイプの実 PID / callback 先 / 受信前 callback / 既存 overload を検証する。
成果物: `ipc-owner.json`、`ipc-legacy.json`、`ja_JP-windows.json` / `en_US-windows.json`（タイトル・全文・tooltip・Automation名・実 bounds）、両 locale の `*-cancel.json`、画面PNG 各3枚、`result.json`。失敗は `*-failed.json` に保存。PNG は RenderTargetBitmap による実ウィンドウ内容のレンダリングで、OS タスク切替やスクリーンリーダー音声の試験ではない。

追加境界の失敗条件:
- `C:\` / `D:\` / UNC share root の名前部分が空になる場合でも、Title と取消ボタンの Automation 名から root を識別できること。対象表示だけを行い、root やネットワークへの圧縮・I/O は実行しない。
- 5,000 件の synthetic group は全 target を保持し、本文の MaxHeight と取消ボタンの可視・画面内 bounds を保つこと。Show 前の準備時間と表示後の測定値を実値として記録し、性能改善・上限時間は断定しない。
- 新しい出力リンクのエラー key は全 17 locale に一度だけ存在し、全訳が `{0}` を保持すること。

追加成果物: 各 locale の `*-roots.json`（C/D/UNC の Title・取消名・本文・bounds）と `*-large-group.json` / `*-large-group.png`（5,000 target、Show 前準備時間、観測時間、target高さ、取消ボタンの画面内配置）。`displayObservationMs` は意図的な 300ms 待機を含む観測時間であり、描画所要時間そのものではない。
依存 DLL・アイコン・ネイティブ資産の一覧は [E2E.Assets.props](../E2E.Assets.props) で共通管理します。既定は本体の Release / win-x64 出力です。別のビルド出力は `-p:Assets=<絶対パス>` で指定でき、従来の `-p:AssetDir=<絶対パス>` も使用できます。両方の指定時は `Assets` を優先します。

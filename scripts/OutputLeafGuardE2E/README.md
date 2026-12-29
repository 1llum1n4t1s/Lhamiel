# 出力 leaf のディレクトリリンク拒否の実経路 E2E

製品の `Program.Main` から圧縮を起動し、自動生成される出力名がフォルダーへのリンク（junction）の場合に、リンクを置換せず終了コード 10 とエラー画面で拒否することを確認します。

製品を Release build した後、次の fixture を `<空の絶対パス>` に用意します。

- `target/preserved.txt`: リンク先に置くダミーファイル
- `target-sha256.txt`: `preserved.txt` の SHA-256（16進）
- `input/payload.txt`: 圧縮する入力
- `input/payload.zip`: `target` を指す junction
- `settings/settings.json`: `"Locale": "ja_JP"`、`"CompressionOutputToSameDirectory": true`

```powershell
dotnet build scripts/OutputLeafGuardE2E/Probe.csproj -c Release -o scripts/OutputLeafGuardE2E/bin/e2e
$env:LHAMIEL_LEAF_GUARD_ROOT = '<空の絶対パス>'
& scripts/OutputLeafGuardE2E/bin/e2e/Lhamiel.Tests.Unit.exe --compress "$env:LHAMIEL_LEAF_GUARD_ROOT\input\payload.txt" --format ZIP
```

通常の Lhamiel や別の GUI E2E と同時に実行しません。合否は `result.json`（終了コード、リンク先の SHA-256、リンクの残存、エラー文言、ダイアログ数）に保存します。片付けるときは、先に junction 自体だけを外してから fixture を削除します。

依存 DLL・アイコン・ネイティブ資産の一覧は [E2E.Assets.props](../E2E.Assets.props) で共通管理します。既定は本体の Release / win-x64 出力です。別のビルド出力は `-p:Assets=<絶対パス>` で指定でき、従来の `-p:AssetDir=<絶対パス>` も使用できます。両方の指定時は `Assets` を優先します。

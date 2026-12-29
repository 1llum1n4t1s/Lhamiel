# AB-01 宛先境界の隔離 E2E

製品の Release DLL の最終配置・退避・復元・部分コピーを直接呼ぶ headless probe。
本体 UI、圧縮エンジン、実ユーザー設定、外部サービスは使わない。
単体テスト追加ではなく、NTFS 上の実ファイルと専用 junction を使う再現確認。

製品を Release build した後に実行する。拒否・dummy境界外不変と正常系を期待する。

```powershell
dotnet run --project scripts/SafetyE2E/BoundaryProbe/BoundaryProbe.csproj -- after
```

- JSON は probe が作る `.codex/gogo-rere-20261007/evidence/boundary-after-result.json`（出力先は probe に固定）。製品 DLL の SHA256 と各ケースを残す。
- dummy fixture は同じフォルダー内の `boundary-after-<guid>`。ログもその配下へ隔離する。
- file symlink の作成権限がない場合はそのケースを `unverified` と記録する。成功扱いにはしない。
- probe 自身は fixture を削除しない。記録された junction leaf を`Cleanup.ps1` 内の `Remove-LocalWorkItem -AllowLeafJunction` で個別に処理し、リンクを残していないことを確認してから fixture root を同じ関数で処理する。
- 清掃コマンドは `pwsh -NoProfile -STA -File scripts/SafetyE2E/BoundaryProbe/Cleanup.ps1 -Phase after`。記録を終えた fixture の junction と root だけを処理し、結果JSON・台帳・probe出力を保持する。非junctionのリンクを発見したら保持して停止する。
- 外部プロセスによる検査後のリンク差替えへの原子的保護は検証しない。

確認範囲: merge の新規/上書き/空dir、合法 root/上位link、通常上書き/skip、部分展開コピー、祖先linkがある復元/退避破棄。

依存 DLL・アイコン・ネイティブ資産は [E2E.Assets.props](../../E2E.Assets.props) で共通管理します。既定の本体 Release / win-x64 出力は維持し、別の出力は `-p:Assets=<絶対パス>` で指定できます。`AssetDir` も互換名として使用でき、両方の指定時は `Assets` を優先します。

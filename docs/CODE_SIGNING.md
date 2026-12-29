# Lhamiel コード署名 (Authenticode) 運用ドキュメント

## 概要

Lhamiel の Setup.exe / Update.exe / 同梱バイナリに Authenticode 署名を付与し、Windows SmartScreen 警告を解消するための運用ガイド。

署名は [Sigilune](https://github.com/1llum1n4t1s/Sigilune) で行う。Certum のクラウド鍵を signtool の `/dlib` から直接使うため、SimplySign Desktop の接続やワンタイムコードの手入力は要らない。手順の正本は `scripts/release-local.ps1` と `scripts/Sigilune.Common.ps1`、規約は[リリース手順](agents/release-process.md)。

### 採用構成

| 項目 | 採用 | 理由 |
|------|------|------|
| 証明書ベンダー | **Certum (Open Source Code Signing)** | 個人開発者・OSS プロジェクト向け最安帯 |
| 配信形態 | **SimplySign Cloud** | USB トークン不要、オンライン本人確認で開始できる |
| 署名方式 | **GitHub Actions で Sigilune 署名・R2 配信** (`.github/workflows/release.yml` が `scripts/release-local.ps1` を実行) | 鍵はクラウドから動かず、本人の PC を使わずにリリースできる |
| 署名ツール | **Sigilune** (内部で Windows SDK の signtool を使う) | 署名後に有効性・署名者・タイムスタンプを検証する |
| 対象バイナリ | Setup.exe / Update.exe / Lhamiel.exe / 同梱 DLL / Shell 拡張 DLL / sparse MSIX | Velopack は `--signTemplate`、Shell 拡張と MSIX は `Invoke-SigiluneSign` で署名する |

署名者は証明書の更新で thumbprint が変わるため、CN（`release-local.ps1` の `$CertSubjectName`）で照合する。

### 重要な仕様 (2026 年現在)

- **証明書最大有効期間**: **459 日** (2026-02-27 以降の CA/B Forum 規制)。複数年プランは中間で再発行が必要なため **1 年プラン推奨**。
- **月次署名上限**: SimplySign Cloud は **5,000 回/月** (Lhamiel のリリース頻度なら大幅に余裕)。
- **dual signature (SHA1 + SHA256) は不要**: SHA1 ルートは 2020-05 失効済み。SHA256 単独で OK。

---

## 初回セットアップ (Certum 申込〜署名開始まで)

### Phase 1: Certum 申込 (所要時間: 10〜30 分)

1. **申込窓口にアクセス**
   - 公式: <https://certum.store/open-source-code-signing-on-simplysign.html> ($58 USD)
   - or 公式 EU: <https://shop.certum.eu/code-signing.html> → "Open Source Cloud" 選択 (€49 EUR)
   - 為替次第で安い方を選択 (両方とも同じ Certum 直販)

2. **入力情報**

   | 項目 | 内容 |
   |------|------|
   | 氏名 | **パスポート英字表記と完全一致** (姓名順、ヘボン式) |
   | 生年月日 | YYYY-MM-DD |
   | 住所 (英訳) | 例: `Apt 101, 1-2-3 Shibuya, Shibuya-ku, Tokyo, 150-0002, Japan` |
   | 電話 | `+81-90-XXXX-XXXX` |
   | メール | `dev@kagayoi.com` |
   | OSS プロジェクト URL | `https://github.com/1llum1n4t1s/Lhamiel` |
   | プロジェクト説明 (英) | Lhamiel - A Windows archive compression/decompression desktop app built with Avalonia UI. MIT licensed, available on GitHub. |
   | ライセンス | MIT (LICENSE ファイルへの直リンク併記) |

3. **決済**: クレジットカード or PayPal (本人が入力)。

### Phase 2: IDnow オンライン本人確認 (所要時間: 数分〜数時間)

決済後に Certum から IDnow への招待メールが届く。スマホで:

1. IDnow アプリ DL or Web 版にアクセス
2. パスポート両面撮影 + 顔の動画記録
3. **住所証明**: 漢字の utility bill (公共料金請求書) は OCR で読めないので **ゆうちょ銀行の英文 bank statement** を使う (日本人ユーザーの定番回避策)
   - ゆうちょダイレクトから英文残高証明書を発行可能
4. IDnow 内で OK が出ると Certum 側審査へ自動連携

### Phase 3: Certum 側審査 (所要時間: 数時間〜2 営業日)

- 審査完了メールが届くまで待機
- 完了したら SimplySign アカウント作成案内が来る

### Phase 4: SimplySign アカウントと Sigilune の登録

1. 招待メールの案内に従い、SimplySign アカウントと TOTP 認証を設定する
2. Sigilune を導入し、`sigilune setup` で Certum アカウントと TOTP 登録情報を資格情報マネージャーへ登録する（実行ファイルは `SIGILUNE_EXE` → PATH → `%USERPROFILE%\.local\Sigilune\bin\sigilune.exe` の順に探す）
3. `sigilune login` が成功することを確かめる
4. CI 用には GitHub の Environment `release` の Secrets に `SIGILUNE_EMAIL` / `SIGILUNE_TOTP_URI` を登録する

---

## リリース時の運用

通常は版タグ `v<version>` の push で起動する `release.yml` が公開する。実行・ローカルでの検証・再開の手順は[リリース手順](agents/release-process.md#リリースの実行)を参照する。

### 署名検証

リリーススクリプトはアップロード前に署名を検証する。手動で確認する場合:

```powershell
# <作業ルート> は release-local.ps1 が表示する作業ディレクトリ
Get-AuthenticodeSignature "<作業ルート>\packages\Lhamiel-win-Setup.exe" | Format-List
# Status='Valid'、SignerCertificate.Subject が CN=Open Source Developer ... で、TimeStamperCertificate があれば OK
```

---

## CI/CD への影響

```text
release.yml (GitHub Actions, Environment "release"):
  guard (Secrets なし: タグ・軽量タグ・main の祖先・Directory.Build.props の版との一致)
  → test
  → 1llum1n4t1s/Sigilune@v1 で導入 → scripts/release-local.ps1 を実行
release-local.ps1 (CI・ローカル共通):
  Native AOT publish (win-x64 / win-arm64) → vpk pack (--signTemplate で Sigilune 署名)
  → 署名検証 → R2 アップロード (R2Distribution.Common.ps1) → 固定名 URL のキャッシュパージ → 旧版クリーンアップ
```

- 資格情報は Environment `release` の Secrets（`SIGILUNE_EMAIL` / `SIGILUNE_TOTP_URI` / `CLOUDFLARE_API_TOKEN`）だけに置く。TOTP の登録情報を持つため、Secrets を読めるワークフローを増やさない。
- CI (`.github/workflows/dotnet-build.yml` / `build.yml`) は PR の未署名ビルド・テスト検証だけを行い、署名・配信はしない。
- 再開手順は [ci-cd.md](agents/ci-cd.md#cicd)、作業ディレクトリ・検証・保持方針は[再開契約](agents/commands.md)を参照する。

---

## トラブルシュート

| 症状 | 原因 | 対処 |
|------|------|------|
| `Sigilune が見つかりません` | 未導入、または場所が違う | 導入するか `SIGILUNE_EXE` で場所を指定する。`sigilune_dlib.dll` は `sigilune.exe` と同じフォルダーに置く |
| `Sigilune のログインに失敗しました` | アカウントまたは TOTP の登録不備 | `sigilune status` で登録を確認する。自動で再試行しない |
| 署名検証に失敗する | 署名者の CN 不一致、またはタイムスタンプなし | 証明書の Subject と `$CertSubjectName` を照合し、署名をやり直す。署名を省略して公開しない |
| 配信後 SmartScreen 警告が消えない | 評判蓄積待ち (OV 証明書は数百〜数千 DL で警告消える) | EV 証明書 (DigiCert 等) なら即時解除、Open Source 版はゆっくり蓄積待ち |
| `signtool` 自体が見つからない | Windows SDK 未インストール | `winget install Microsoft.WindowsSDK` |

---

## 障害復旧

### 証明書 (秘密鍵) 漏洩疑い

1. **即座に Certum に失効依頼**: <https://support.certum.eu/> 経由で revocation request
2. **既に配信済みのバイナリは CRL/OCSP で自動的に invalid 化**される (クライアント側は数時間〜数日で反映)
3. **新規証明書を申込み** (€49 × 新規分)、署名し直して再リリース

### Certum アカウント乗っ取り

- SimplySign の 2FA を再設定し、Sigilune と Environment `release` の TOTP 登録情報を更新する
- 全リカバリコードを再発行
- 直近の署名履歴を Certum サポート経由で確認

### Cert 失効後の Lhamiel クライアント挙動

- Velopack `SimpleWebSource` は **署名検証しないため** 配信は継続可能 (HTTPS のみ検証)
- ただし新規ユーザーのインストール時に Windows 側で「証明書が失効しています」警告が出る
- → タイミング的に **即座に新証明書で再署名 → R2 上書き再アップロード** が望ましい

---

## 関連 URL

### Certum
- 公式 EU ショップ: <https://shop.certum.eu/>
- 公式 USD ショップ: <https://certum.store/>
- サポート: <https://support.certum.eu/>

### 参考記事 (日本人開発者の実例)
- <https://www.devas.life/code-signing-certificate-for-indie-developers/>
- <https://piers.rocks/2025/10/30/certum-open-source-code-sign.html>
- <https://www.msz.it/a-cheap-code-signing-certificate-for-open-source-projects-by-certum-asseco-an-honest-review-walkthrough/>

### Velopack 署名仕様
- <https://docs.velopack.io/packaging/signing>
- <https://docs.velopack.io/reference/cli/content/vpk-windows>

### Authenticode 仕様
- Microsoft Authenticode Specification: <https://learn.microsoft.com/en-us/windows/win32/seccrypto/cryptography-tools>
- RFC 3161 Time-Stamp Protocol: <https://www.rfc-editor.org/rfc/rfc3161>

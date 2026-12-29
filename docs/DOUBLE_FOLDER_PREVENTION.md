# 二重フォルダ防止ロジック

## 現在の仕様

`CreateArchiveNameFolder` 設定に基づくシンプルな判定方式（元データの改変は一切行わない）:

- **ON + ルートがアーカイブ名と一致するフォルダ1つだけ**（ルート直下にファイルがない。大文字・小文字は区別しない）: フォルダ作成スキップ（`ShouldSkipFolderCreation`）→ `baseDir` に直接展開
- **ON + それ以外**: `baseDir/アーカイブ名/` フォルダを作成して展開
- **OFF**: 常に `baseDir` に直接展開

ルートの判定では `__MACOSX` などのシステム用の項目を数えない。LHA/LZH も同じ条件で判定する。

### 主要メソッド

- `ArchiveExtractor.GetArchiveStructureInfo()`: アーカイブのルート構造を解析し `ShouldSkipFolderCreation` フラグを算出
- `ArchiveExtractor.GetArchiveBaseName()`: 複合拡張子（`.tar.gz` 等）を正しく除去してベース名を返す
- `ArchiveExtractor.StageInnerTarAsync()`: 圧縮済み TAR（`.tar.gz`・`.tgz` 等）は外側だけを一時フォルダーへ展開し、中の TAR の構造で判定する。TAR は元のアーカイブ名から付け直すので、フォルダー名も一致判定も元の名前が基準になる

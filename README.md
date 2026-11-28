# vimeu for Windows

[eswai/vimeu](https://github.com/eswai/vimeu) の Windows（TSF）向け C#（.NET 10）実装です。
Mozc の辞書と接続コスト行列をそのまま使い、変換コスト計算・`vimeu.dic` バイナリフォーマット・ユーザー辞書 TSV 3 ファイルを macOS 版と完全互換で実装しています。

設計の詳細は [DESIGN.md](DESIGN.md) を参照してください。

## アーキテクチャ概要

- **極薄 NativeAOT TSF COM DLL (`VimeuTip.dll`)** — 対象プロセス（x64 / x86 / UWP AppContainer / 管理者昇格アプリ）にロードされるネイティブ COM DLL。JIT 不要（ACG 対応）・インプロセス Win32 候補ポップアップ描画。
- **単一常駐ホスト (`VimeuHost.exe`)** — 52.3MB `vimeu.dic` の `MemoryMappedFile` 参照・変換エンジン・セッション状態機械・ユーザー辞書 TSV ストア・WPF（Windows 11 Fluent テーマ）調整ウィンドウを 1 プロセスに集約。

## ビルドとテスト

```powershell
# ソリューション全体のビルドと単体テスト
dotnet build Vimeu.sln
dotnet test Vimeu.sln

# NativeAOT TSF COM DLL のパブリッシュ (win-x64 / win-x86)
dotnet publish src\Vimeu.Tsf\Vimeu.Tsf.csproj -c Release -r win-x64 /p:PublishAot=true
dotnet publish src\Vimeu.Tsf\Vimeu.Tsf.csproj -c Release -r win-x86 /p:PublishAot=true
```

## 辞書の生成と検証

Mozc の `src/data` を `dict\mozc` に配置（または `--mozc-data` で指定）して `vimeu.dic` を生成します。

```powershell
dotnet run -c Release --project src\Tools\vimeu-dictbuild -- pack --mozc-data dict\mozc --out dict\vimeu.dic
dotnet run -c Release --project src\Tools\vimeu-dictbuild -- verify --dic dict\vimeu.dic --mozc-data dict\mozc
dotnet run -c Release --project src\Tools\vimeu-dictbuild -- inspect dict\vimeu.dic --sample 10
```

## 変換評価・調整ウィンドウのプレビュー

```powershell
# 単文変換のコスト内訳を確認
dotnet run -c Release --project src\Tools\vimeu-eval -- --dic dict\vimeu.dic --convert きょうはいいてんきですね

# テストセット精度回帰
dotnet run -c Release --project src\Tools\vimeu-eval -- --dic dict\vimeu.dic --testset corpus\mozc_evaluation.tsv

# TSF 登録なしで調整ウィンドウを単体起動
dotnet run --project src\Tools\vimeu-preview -- --dic dict\vimeu.dic --reading きょうはいいてんきですね
```

## Windows への登録（管理者 PowerShell）

```powershell
# 登録
dotnet run -c Release --project src\Tools\vimeu-reg -- register `
  --dll64 src\Vimeu.Tsf\bin\Release\net10.0-windows\win-x64\publish\VimeuTip.dll `
  --host  src\Vimeu.Host\bin\Release\net10.0-windows\VimeuHost.exe

# 解除
dotnet run -c Release --project src\Tools\vimeu-reg -- unregister
```

## ライセンス

独自コードは [BSD 3-Clause License](LICENSE) です。Mozc 由来データの著作権表示および条件は [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) を参照してください。

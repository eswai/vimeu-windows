# vimeu for Windows 全体設計書（C# / .NET 10）

macOS 向けかな漢字変換 IME [eswai/vimeu](https://github.com/eswai/vimeu) の設計思想と変換仕様を忠実に継承し、Windows（Text Services Framework: TSF）向けに C#（.NET 10）で再構築するための全体設計を定義する。

---

## 1. 設計の基本方針

### 1.1 原典（macOS 版 vimeu）から **100% そのまま継承するもの**

1. **Mozc 同一コストモデル・自由パラメータなし**
   - `google/mozc` の `src/data`（`dictionary00..09.txt`, `id.def`, `connection_single_column.txt`, `boundary.def`）を前処理なしで直読みする。
   - 変換は前向き Viterbi + 後ろ向き A\* による文全体の厳密 k-best のみ。文節境界操作・予測変換・自動学習・rewriter 一式は持たない。
   - 候補コストの恒等式 `cost == wordCost + connectionCost + collocationCost` を厳密に維持する。
2. **バイナリ辞書 `vimeu.dic` フォーマットのバイト単位互換**
   - リトルエンディアン・8 バイト境界整列・192B ヘッダ（magic `VIMEUDIC`, version `1`, FNV-1a ハッシュ）+ 9 セクション構成をそのまま踏襲する。
   - macOS 版でビルドした `vimeu.dic`（約 52.3MB）をそのまま Windows 版で `MemoryMappedFile` として読め、逆も成立する。
   - 同点解決規則（表層形の UTF-8 バイト順 → `lid` → `rid` 順）も完全一致させ、`corpus/mozc_evaluation.tsv`（文精度 91.14%）等の精度回帰値を一致させる。
3. **ユーザー辞書 TSV 3 ファイルの完全互換**
   - `user_word.tsv`, `user_collocation.tsv`, `user_connection.tsv` の列構造・ソート順・エスケープ・合成規則（単語 `(読み, 表層)` キー、共起 `±3453` 窓 & 負の共起ハード除外、接続の品詞名キー & `±500` 刻み）を完全一致させる。
   - macOS と Windows 間で Git やクラウドストレージ経由でそのままユーザー辞書ディレクトリを共有できる。
4. **入力・編集体験の核となる機能**
   - ローマ字オートマトン（`RomajiConverter`）、数字の全角・半角候補展開、ライブ変換、入力停止後の自動確定、長い入力の部分確定（`PartialCommit` + `PartialCommitStability` + 直前語 `rid` 文脈引き継ぎ）、確定直後の Backspace 再変換（`CommitUndo`）、および調整ウィンドウ（単語・共起・接続・設定ペイン）。
5. **外部パッケージ依存ゼロの原則**
   - 実行時コードは .NET 10 標準ライブラリと Windows OS 標準 API（Win32 / TSF / Direct2D / WPF）のみで完結させ、サードパーティ NuGet パッケージへの実行時依存を持たない（単体テストランナーを除く）。

### 1.2 Windows 向けに適合・再設計するもの

| 領域 | macOS 版 (`eswai/vimeu`) | Windows 版（本設計） | 理由 |
|---|---|---|---|
| **IME フレームワーク** | InputMethodKit (`IMKInputController`) | **Windows TSF (`ITfTextInputProcessorEx`)** | Windows 標準のモダン IME API |
| **プロセス構成** | 単一プロセス (`VimeuIME.app`) ※IMKit 自体がアプリ外プロセス | **極薄 NativeAOT TSF DLL (`VimeuTip.dll`) + 単一常駐ホスト (`VimeuHost.exe`)** | TSF は全対象アプリへ DLL をインプロセス注入するため（§2 で詳述） |
| **候補パネル UI** | AppKit `NSPanel` + SwiftUI | **Win32 Popup `HWND` + Direct2D / DirectWrite**（`VimeuTip.dll` 内） | 管理者権限アプリ上（UIPI 回避）・UWP 上でも遅延ゼロで最前面描画するため |
| **調整ウィンドウ UI** | SwiftUI (`NSWindow`, Unified Toolbar) | **.NET 10 WPF（標準 Windows 11 Fluent テーマ）**（`VimeuHost.exe` 内） | 外部依存ゼロ・4,000 行超の仮想化テーブル・ライト/ダーク対応・CLI スナップショット容易性 |
| **IME ON/OFF 概念** | OS 入力ソース切替（常時かな入力） | **IME 開閉状態（`あ` / `A`）の管理を追加** | Windows 日本語環境では 1 つの IME プロファイル内で `半角/全角` 等により英数/かなを切り替えるため |
| **全角空白キー** | `Option + Space` | **`Shift + Space`**（設定変更可） | Windows では `Alt + Space` がウィンドウのシステムメニュー起動の OS 予約ショートカットであるため |

---

## 2. プロセス構成とアーキテクチャ

> [!IMPORTANT]
> macOS の IMKit では OS が最初から `VimeuIME.app` を独立した 1 プロセスとして起動し、各アプリと IPC で繋いでいる。一方 **Windows の TSF は、IME の COM DLL をすべてのクライアントアプリ（`notepad.exe`, `chrome.exe`, `explorer.exe`, UWP アプリ, 32bit アプリ等）のプロセス空間へ直接ロードする**。この構造差を吸収するのが Windows 版設計の最重点となる。

### 2.1 なぜ「極薄 NativeAOT TIP + 常駐ホストプロセス」の 2 層にするか

もし変換エンジンや通常の .NET CLR（JIT）をそのまま TSF DLL に入れると、Windows 特有の 5 つの問題に直面する。

1. **ACG（Arbitrary Code Guard）によるクラッシュ**: Microsoft Edge 等の保護プロセスは動的コード生成（JIT）を OS レベルで禁止しており、通常の C#（CoreCLR JIT）製 COM DLL はロードに失敗する。→ **`.NET 10 NativeAOT`（事前ネイティブコンパイル）が必須**。
2. **AppContainer サンドボックスの壁**: UWP アプリや Windows 検索（`SearchHost.exe`）内では、インプロセス DLL も AppContainer 権限に制限され、`%APPDATA%\Vimeu\user_*.tsv` の読み書きや `Ctrl+;` での別 EXE 起動（`CreateProcess`）がブロックされる。
3. **メモリ重複と 32bit (WOW64) 空間圧迫**: デスクトップ上で 20〜30 プロセスに IME がロードされた際、各プロセスが個別に GC ヒープ・品詞表・オーバーレイ辞書を持つとメモリが無駄になり、32bit アプリの 2GB アドレス空間も圧迫する。
4. **DLL ファイルロックによる開発効率の悪化**: 一度 `explorer.exe` 等にロードされた TSF DLL は OS にロックされ、サインアウトやプロセス強制終了なしに上書きビルドできない。
5. **ブレークポイントによるデスクトップ凍結**: TSF キーフック内でデバッガを止めると入力系全体が固まる。

そこで Mozc や CorvusSKK と同様、**対象プロセスに注入される `VimeuTip.dll` を極限まで薄く保ち（NativeAOT）、状態機械・変換エンジン・mmap 辞書・調整 UI を単一のユーザーセッション常駐プロセス `VimeuHost.exe` に集約する**。これにより macOS 版の「システム全体で辞書とエンジンは 1 インスタンスのみ」という性質が Windows 上でそのまま再現される。

### 2.2 システム全体構成図

```mermaid
flowchart TB
    subgraph ClientApp["クライアントアプリ プロセス (x64 / x86 / UWP AppContainer / 管理者昇格)"]
        TSF["Windows TSF Manager"]
        subgraph TIP["VimeuTip64.dll / VimeuTip32.dll (C# .NET 10 NativeAOT)"]
            COM["TSF COM アダプタ<br/>(KeyEventSink / EditSession / Composition)"]
            CandUI["候補ポップアップ HWND<br/>(Win32 + Direct2D / DirectWrite)"]
            MsgWnd["非同期通知受信用<br/>HWND_MESSAGE (STA)"]
            PipeClient["Named Pipe クライアント"]
        end
        TSF <--> COM
        COM --> CandUI
        PipeClient --> MsgWnd
        MsgWnd --> COM
        COM <--> PipeClient
    end

    subgraph HostProc["VimeuHost.exe (単一常駐プロセス / .NET 10 / Medium Integrity)"]
        PipeServer["Named Pipe サーバー<br/>(AppContainer / Admin 双方から接続可)"]
        subgraph Core["ポータブルコア (OS・UI 非依存)"]
            Session["Vimeu.Input<br/>(Romaji / InputBuffer / Session状態機械 /<br/>PartialCommit / CommitUndo / Debounce)"]
            Engine["Vimeu.Engine<br/>(Lattice + Viterbi + A* NBest +<br/>OverlaidDictionary + Collocation)"]
            Dict["Vimeu.Dict<br/>(MemoryMappedFile Reader)"]
            UserDict["Vimeu.UserDict<br/>(TSV Store & Editor)"]
        end
        subgraph HostUI["ホスト UI (.NET 10 WPF Fluent)"]
            AdjWnd["調整ウィンドウ (単一インスタンス再利用)<br/>[単語 | 共起 | 接続 | 設定]"]
            Tray["タスクトレイ / 言語バー連携"]
        end

        PipeServer <--> Session
        Session <--> Engine
        AdjWnd <--> Engine
        AdjWnd <--> UserDict
        Engine --> Dict
        Engine --> UserDict
    end

    subgraph Storage["ディスク上のデータ (macOS 版と完全互換)"]
        DicFile[("vimeu.dic (52.3MB)<br/>%ProgramFiles% または %LOCALAPPDATA%")]
        TSVFiles[("user_word.tsv<br/>user_collocation.tsv<br/>user_connection.tsv<br/>%APPDATA%\\Vimeu\\")]
        SettingsFile[("settings.json<br/>%APPDATA%\\Vimeu\\")]
    end

    PipeClient <==>|"双方向 Named Pipe<br/>(同期キー応答 + 非同期ライブ変換Push)"| PipeServer
    Dict -.->|"mmap (読み取り専用)"| DicFile
    UserDict <-->|"原子的書き換え"| TSVFiles
    Session <--> SettingsFile
```

### 2.3 この構成がもたらす開発・運用上の利点

- **95% の開発が DLL 再登録なしで完結**: ローマ字規則・状態遷移・ライブ変換・部分確定・Viterbi・調整 UI はすべて `VimeuHost.exe` 側にあるため、`VimeuHost.exe` を再起動するだけで 1 秒で変更を試せ、Visual Studio でブレークポイントも自由に貼れる。
- **AppContainer からの `Ctrl+;`（調整ウィンドウ起動）が自然に動く**: UWP アプリ内で `Ctrl+;` を押しても、IPC メッセージを受けた `VimeuHost.exe`（通常のデスクトップ権限）が自身の調整ウィンドウを前面化するだけなので、サンドボックス制約に一切引っかからない（`VimeuTip.dll` 側で送信直前に `AllowSetForegroundWindow(hostPid)` を呼ぶことでフォーカス権を委譲する）。
- **管理者アプリ上でも候補ウィンドウが確実に前面に出る**: 候補ポップアップ（`CandUI`）は `VimeuTip.dll` 内で対象アプリと同一プロセス・同一 Integrity Level で描画するため、UIPI（User Interface Privilege Isolation）に阻まれない。
- **`VimeuHost.exe` の自動起動と耐障害性**: Windows サインイン時（`HKCU\...\Run`）に常駐開始するほか、万一停止していても通常のデスクトップアプリからの初回接続時に `VimeuTip.dll` が自動起動する。ホスト不在・タイムアウト時は `VimeuTip.dll` がキーを素通し（フェイルオープン）し、OS の入力不能を絶対に起こさない。

---

## 3. ソリューション・モジュール構成

`Package.swift` のモジュール境界を踏襲し、**ポータブルコア 5 プロジェクトは Windows API にも WPF にも一切依存しない純粋な `net10.0` ライブラリ**とする。

```text
vimeu-windows/
├── Vimeu.sln
├── DESIGN.md                      # Windows 版設計ドキュメント（正本）
├── src/
│   ├── Vimeu.Dict/                # [net10.0] vimeu.dic の mmap Reader / Writer / FNV-1a Hash
│   ├── Vimeu.UserDict/            # [net10.0] 単語・共起・接続の編集モデルと原子的 TSV ストア
│   ├── Vimeu.Engine/              # [net10.0] Lattice, Viterbi, NBest(A*), OverlaidDictionary,
│   │                              #           Collocation, PartialCommitBoundaryRules, DictionaryEditor
│   ├── Vimeu.Input/               # [net10.0] RomajiConverter, InputBuffer, 設定値,
│   │                              #           ImeSession (Direct/Composing/Converting, PartialCommit,
│   │                              #           PartialCommitStability, CommitUndo, LiveConversionCoordinator)
│   ├── Vimeu.Ipc/                 # [net10.0] Named Pipe 用ゼロリフレクション軽量バイナリプロトコル
│   │                              #           (Vimeu.Tsf の NativeAOT と Vimeu.Host の双方から参照)
│   ├── Vimeu.Tsf/                 # [net10.0-windows, PublishAot=true, NativeLib=Shared]
│   │                              #   → VimeuTip64.dll (win-x64) / VimeuTip32.dll (win-x86)
│   │                              #   TSF COM 実装 + Direct2D/DirectWrite 候補ウィンドウ + Pipe Client
│   ├── Vimeu.Host/                # [net10.0-windows, UseWPF=true] → VimeuHost.exe
│   │                              #   Named Pipe Server + セッション管理 + タスクトレイ + 調整ウィンドウ
│   └── Tools/
│       ├── vimeu-dictbuild/       # [net10.0] Mozc src/data → vimeu.dic ビルド・検証・検査 CLI
│       ├── vimeu-eval/            # [net10.0] 単文変換内訳表示・コーパス精度/速度ベンチマーク CLI
│       ├── vimeu-preview/         # [net10.0-windows] TSF 登録なしで調整ウィンドウを単体起動・PNG 出力
│       └── vimeu-reg/             # [net10.0-windows] TSF プロファイル登録/解除・インストール補助 CLI
├── tests/
│   ├── Vimeu.Dict.Tests/          # .dic ラウンドトリップ・バイナリ互換性検証
│   ├── Vimeu.UserDict.Tests/      # TSV 読み書き・ソート・エスケープ検証
│   ├── Vimeu.Engine.Tests/        # Viterbi / 全経路列挙との A* 一致 / 共起窓 / 接続 1 セル不変性検証
│   ├── Vimeu.Input.Tests/         # ローマ字 / 部分確定 / 安定確認 / 再変換 / デバウンス状態遷移検証
│   └── Vimeu.Ipc.Tests/           # プロトコル直列化・Named Pipe 往復・世代破棄テスト
├── dict/                          # Mozc src/data 配置先 & 生成された vimeu.dic (gitignore)
└── corpus/                        # mozc_evaluation.tsv 等の精度回帰用テストセット
```

---

## 4. 主要コンポーネントの詳細設計

### 4.1 `Vimeu.Dict` / `Vimeu.Engine`（C# パフォーマンス設計）

Swift 版の高速性（Apple M4 で 3,800 文/秒）と同等以上の速度を C# で出すため、ヒープ確保を徹底的に排除する。

- **`MemoryMappedFile` によるゼロコピー参照**:
  - `MemoryMappedFile.CreateFromFile(..., FileMode.Open, null, 0, MemoryMappedFileAccess.Read)` から `SafeMemoryMappedViewHandle.AcquirePointer(ref byte* basePtr)` を取得し、プロセス終了または辞書差し替えまで保持する。
  - 接続コスト `transitionCost(rid, lid)` は `*(short*)(connPtr + ((nint)rid * posCount + lid) * 2)` のポインタ算術 1 回で完結させる（境界チェックの上でインライン化）。
  - ソート済みキー表の共通接頭辞検索は `stackalloc byte[16]` にかなのアルファベットコードを詰め、`ReadOnlySpan<byte>` 上の二分探索で行うことで **辞書引き中の文字列アロケーションをゼロ**にする（表層形 `string` の生成はヒットしたトークンまたは確定候補の復元時のみ、あるいは表層オフセット `uint surfaceRef` のままラティスに保持して上位候補のみ UTF-8 デコードすることも可能。ただし編集表層照合との兼ね合いはベンチマークで決定する）。
- **オーバーレイ辞書の高速フィルタ（原典 §2.3 完全準拠）**:
  - 単語編集: 編集された表層形の `HashSet<string>`（または `surfaceRef` の `BitArray` / `HashSet<uint>`！システム辞書内エントリならビルド時に `surfaceRef` に解決しておけば **ラティス走査中に `string` 確保すらゼロで `HashSet<uint>` 判定できる**）を前段に置く。
  - 接続編集: `bool[posCount]`（2,672 バイト）の行フラグ配列を置き、`hasRowEdit[rid]` が `true` のときだけ辞書を引く。
  - スレッド安全性: 調整ウィンドウで編集が保存されるたび、新しい不変の `OverlaidDictionary` インスタンスを構築し、`Volatile.Write` / `Interlocked.Exchange` でアトミックに差し替える。走行中の変換は旧スナップショットを安全に読み切る。
- **Unicode スカラ単位の扱い**:
  - Swift の `Unicode.Scalar` 配列は C# の `System.Text.Rune`（`string.EnumerateRunes()`）に対応する。
  - Swift の `Character`（拡張書記素クラスタ、部分確定の文字数カウント等で使用）は C# 標準の `System.Globalization.StringInfo.GetNextTextElementLength` に対応する。UTF-16 `char` 数と混同しないよう、`Vimeu.Input` 内で明確に型・ヘルパーを分ける。

### 4.2 `Vimeu.Tsf`（Windows TSF インプロセス DLL）

`.NET 10` の `<PublishAot>true</PublishAot>` と `System.Runtime.InteropServices.Marshalling`（`[GeneratedComClass]`, `[GeneratedComInterface]`）を用いて、C++ を 1 行も混ぜずに純 C# でネイティブ COM DLL を生成する。

- **エクスポート関数 (`[UnmanagedCallersOnly]`)**:
  - `DllGetClassObject`
  - `DllCanUnloadNow` — NativeAOT ランタイムはアンロード後の再初期化をサポートしないため、常に **`S_FALSE` を返してアンロードを抑止**する（メモリ使用量が極小なため実害はなく、クラッシュを確実に防ぐ定石）。
  - `DllRegisterServer` / `DllUnregisterServer`（または管理者権限インストーラ `vimeu-reg.exe` に集約）。
- **実装する主要 TSF インターフェース**:
  - `ITfTextInputProcessorEx` (`ActivateEx` / `Deactivate`)
  - `ITfThreadMgrEventSink` (`OnSetFocus` 等 — フォーカス切替時の確定/状態クリア、`DESIGN.md §4.3` 相当)
  - `ITfKeyEventSink` (`OnTestKeyDown`, `OnKeyDown`, `OnPreservedKey`)
  - `ITfCompositionSink` (`OnCompositionTerminated` — マウスクリック等で外部から強制確定された際の同期と `CommitUndo` リセット)
  - `ITfDisplayAttributeProvider` / `ITfDisplayAttributeInfo`（未確定文字列の下線描画属性）
  - `ITfLangBarItemButton`（言語バー / システムトレイからの「ライブ変換 ON/OFF」「調整...」メニュー提供）
  - `ITfCompartmentEventSink`（`GUID_COMPARTMENT_KEYBOARD_OPENCLOSE` を監視・更新し、Windows タスクバーの **`あ` / `A`** 表示や外部ツールの IME 制御と双方向同期する）
- **EditSession と非同期更新の同期**:
  - TSF の規則上、ドキュメントの読み書き（`ITfComposition` の開始・文字列更新・確定・再変換範囲取得）はすべて UI スレッド（STA）上の `ITfEditSession::DoEditSession` 内でしか行えない。
  - ライブ変換・部分確定・自動確定のように `VimeuHost.exe` から非同期で結果が届くケースでは、パイプ受信スレッドが STA スレッド上の隠しウィンドウ（`HWND_MESSAGE`）へ `PostMessageW(WM_VIMEU_ASYNC_RESULT)` を投げ、STA スレッド側で `RequestEditSession(TF_ES_SYNC | TF_ES_READWRITE)` を実行する。要求世代番号（`generationId`）を突き合わせ、古い結果は破棄する。

### 4.3 `CommitUndo`（確定直後の Backspace / Ctrl+Backspace 再変換）の TSF 実装

macOS 版で最もクライアント依存のノウハウが詰まっていた箇所（`DESIGN.md §4.1`）は、TSF では以下のように設計する。

1. 確定時、`VimeuHost` は確定テキスト `S`・読み・`previousRightID` を `CommitUndo` に記録し、`VimeuTip` にも「直前確定テキスト `S` あり」の軽量フラグを返す。次の任意のキー（矢印・クリック・別文字）が来たら即座にクリアする。
2. 直後のキーが `Backspace`（設定 ON 時）または `Ctrl+Backspace` の場合、`VimeuTip` は `ITfEditSession`（Read/Write）内で現在の選択範囲 `ITfRange` を取得する:
   - 選択範囲が空でない（範囲選択中）なら不発とし、通常の Backspace としてアプリへ通す。
   - 選択位置の複製 `ITfRange` を `ShiftStart(ec, -S.Length, out int shifted, null)` で直前に伸ばし、`GetText` で得た文字列が `S`（UTF-16 長一致・内容一致）であるか検証する。Google Docs 等の Web キャンバス系で文字列が返らない・一致しない場合は安全に通常の Backspace へフォールバックする。
3. **一致した場合**: TSF 標準の `ITfContextComposition::StartComposition(ec, matchedRange, sink, out composition)` をその `matchedRange` に対して直接呼び出す。
   - Win32 / WPF / メモ帳 / 標準エディタでは、これだけで **アプリに偽の Backspace を送ることなく、確定済み文字列の範囲がアトミックに未確定状態（Converting）へ戻る**。
   - **Chromium / Electron 系（Chrome, Edge, VS Code, Slack, Claude Desktop 等）の検証ポイント**: TSF 対応版 Chromium（`TSFBridge`）は macOS の `NSTextInputClient` と異なり `StartComposition` による既存範囲の再コンポジション（`ITfFnReconversion` と同じ経路）を標準サポートしているが、万一特定アプリで競合が見つかった場合に備え、クライアントの実行ファイル名（`GetModuleFileNameW` — TSF はインプロセスなのでサンドボックス下でも自プロセス名を確実に取得可能！）に応じたワークアラウンド分岐を持てる構造にしておく。

### 4.4 Named Pipe IPC プロトコル (`Vimeu.Ipc`)

- **パイプ名**: `\\.\pipe\VimeuIme_<UserSID>`（マルチユーザー環境でも衝突しないようログオンユーザーの SID を付与）。
- **セキュリティ記述子 (DACL / SACL)**:
  - 同一ユーザー (`Creator Owner` / 現在ユーザーの SID): フルアクセス
  - `ALL APPLICATION PACKAGES` (`S-1-15-2-1`) および `ALL RESTRICTED APPLICATION PACKAGES` (`S-1-15-2-2`): 読み書き許可（UWP / AppContainer 対応）
  - Mandatory Label: `Low` (`S:(ML;;NW;;;LW)`)（低整合性プロセスからの接続許可）
  - これにより **AppContainer・通常アプリ・管理者昇格アプリのすべて**が単一の `VimeuHost.exe` と安全に通信でき、他ユーザーからはアクセスできない。
- **フレーミング**: `[Length: int32][MessageType: byte][RequestId/GenerationId: uint64][Payload...]` の固定バイナリシリアライザ（`BinaryPrimitives` ベース）。JSON やリフレクションを使わないため NativeAOT でコードサイズゼロ・マイクロ秒単位（約 20〜40µs）の往復速度になる。
- **高速パス**: IME が OFF（`A` モード）かつ `Ctrl+;` 等のホットキーでもない通常打鍵は、`VimeuTip.dll` 内のローカルフラグ判定だけで **IPC 通信すら行わず 0ns で `pfEaten = FALSE` を返す**。

### 4.5 Windows 向けキーバインド設計

macOS 版の操作体系を守りつつ、Windows 日本語キーボード（JIS）・英語キーボード（US）の標準キーを自然に統合する。

| 状態 | キー | 動作 | 備考 |
|---|---|---|---|
| 常時 | `半角/全角` / `Alt + ~` | IME ON（`あ`）⇔ OFF（`A`）切替 | 未確定入力がある場合は確定して OFF へ |
| IME OFF (`A`) | `変換` / `ひらがなカタカナ` | IME ON（`あ`）へ切替 | Windows 標準操作 |
| IME ON (`あ`) | `無変換`（入力なし時） | IME OFF（`A`）へ切替 | Mac 風単打切替ツールとも親和性が高い |
| いつでも | `Ctrl + ;` | **調整ウィンドウを開く**（編集中/直近の読みを自動セット） | 原典共通 |
| いつでも（Direct / Composing） | `Shift + Space` | **全角スペース（`U+3000`）入力** | 原典の `Option+Space` の Windows 対応版 |
| Direct（確定直後） | `Backspace`（設定 ON 時）/ `Ctrl + Backspace` | 直前の確定を取り消して再変換（Converting へ） | 原典共通（`CommitUndo`） |
| Composing | ローマ字 / 数字 / `,` `.` `/` `-` | 読みバッファへ入力（ライブ変換時はインライン変換） | 原典共通 |
| Composing | `Space` / `変換` | 変換開始（Converting・候補パネル表示へ） | `変換` キーも `Space` と等価に扱う |
| Composing | `Ctrl + J` / `Ctrl + U` / `F6` | ひらがな候補へ強制変換 | 原典 `Ctrl+J` + Windows 標準 `Ctrl+U` / `F6` |
| Composing | `Ctrl + K` / `Ctrl + I` / `F7` | 全角カタカナ候補へ強制変換 | 原典 `Ctrl+K` + Windows 標準 `Ctrl+I` / `F7` |
| Composing | `Enter` / `Ctrl + M` | 表示どおり確定 | 原典共通 |
| Composing | `Esc` | 入力を全取消（Direct へ） | 原典共通 |
| Converting | `Space` / `変換` / `↓` | 次の候補（10 件単位ページング） | 原典共通 |
| Converting | `Shift + Space` / `↑` | 前の候補 | Windows 標準の候補逆送り |
| Converting | `1`〜`9` | 現在のページ内の番号で直接確定 | ページ内 1〜9 対応 |
| Converting | `Enter` / `Ctrl + M` | 選択中の候補を確定 | 原典共通 |
| Converting | `Esc` / `Backspace` | 変換を取り消して Composing（読み保持）へ戻る | 原典共通（状態を 1 枚巻き戻す） |

### 4.6 調整ウィンドウ（`Vimeu.Host` / WPF Windows 11 Fluent UI）

macOS 版 `AdjustmentView.swift` の構成と情報設計を忠実に再現する。

- **上部固定領域**:
  1. セグメント切替バー: **`[ 単語 | 共起 | 接続 | 設定 ]`**（切替時も下の読み入力欄の位置が動かないレイアウト）
  2. かな読み入力欄（開いた瞬間に編集中または直近確定の読みが入る）
  3. **候補リスト（仮想化 `ListView`）**: 分割表示 + `単語コスト` / `接続コスト` の積み上げ横棒グラフ + `合計` マーカー（共起発火時はツールチップと合計位置に反映）。4,000 件超（例: `みなみ` 4,093 候補）でも遅延しないよう `VirtualizingStackPanel` で遅延描画する。行クリックで下の「単語」ペインの該当 `(読み, 表層)` 行をハイライト＆順次スクロール（`ScrollIntoView`）し、「接続」ペインの対象経路を切り替える。
- **下部切替ペイン**:
  - **単語**: コスト昇順一覧（表記・品詞・同表記時の読み）、`強める (-500)` / `弱める (+500)` / 数値直接編集 / `削除（復活）` / `リセット`、および新規名詞追加ダイアログ（初期コスト `1000`、`unknown_id` 付与）。
  - **共起**: 種別（`正の共起` / `負の共起`）+ 選択中候補の自立語ドロップダウン 2 つによる登録、登録済み一覧と有効バッジ・削除。
  - **接続**: 選択中候補の `BOS → … → EOS` 各遷移の品詞名とコスト一覧、単語と同じ 5 操作 + 大域影響の注意書き（`vimeu-eval --user` 案内と編集セル数表示）。
  - **設定**: ライブ変換の待ち時間（ms）、入力停止後の自動確定 ON/OFF・待ち時間、部分確定 ON/OFF・開始文字数（初期値 40）・ライブ変換 OFF 時の確定方法（漢字/かな）・候補安定確認 ON/OFF・追加文字数（初期値 5）、確定直後の Backspace 再変換 ON/OFF。

---

## 5. 段階的実装ロードマップと検証計画

IME 本体（TSF）から書き始めるとデバッグが困難なため、**下層の純 C# コアから積み上げ、各段階で機械的検証（原典 §5 の 7 段階）をパスさせてから TSF 層へ進む**。

```mermaid
flowchart LR
    P1["Phase 1<br/>辞書基盤<br/>(Vimeu.Dict +<br/>dictbuild)"] --> P2["Phase 2<br/>変換エンジン &<br/>ユーザー辞書<br/>(Engine + eval)"]
    P2 --> P3["Phase 3<br/>入力・状態機械<br/>(Vimeu.Input)"]
    P3 --> P4["Phase 4<br/>ホスト & 調整 UI<br/>(Vimeu.Host +<br/>preview)"]
    P4 --> P5["Phase 5<br/>TSF DLL & 候補 UI<br/>(Vimeu.Tsf +<br/>vimeu-reg)"]
    P5 --> P6["Phase 6<br/>実アプリ互換性 &<br/>パッケージング"]
```

| フェーズ | 実装対象 | 完了条件（検証ゲート） |
|---|---|---|
| **Phase 1: 辞書基盤** | ソリューション骨格、`Vimeu.Dict`、`vimeu-dictbuild` (`pack`, `verify`, `inspect`) | Mozc `src/data` から約 52.3MB の `vimeu.dic` を数秒で生成し、`verify` で全 2,672 品詞名・boundary・接続サンプル・単語サンプルが原本と差分ゼロで一致すること。 |
| **Phase 2: 変換エンジン & ユーザー辞書** | `Vimeu.UserDict`、`Vimeu.Engine`（Lattice, Viterbi, A\* NBest, OverlaidDictionary, Collocation）、`vimeu-eval` | ① 小ラティスでの全経路列挙と A\* n-best の完全一致テスト通過<br/>② 単語/共起/接続編集の単体テスト通過（`cost == word + conn + coll` 恒等式、共起窓 3453 上限、接続 1 セル不変性）<br/>③ **`mozc_evaluation.tsv` で文精度 91.14%**（原典と完全一致）および数千文/秒のスループット達成。 |
| **Phase 3: 入力・状態機械** | `Vimeu.Input`（ローマ字変換、数字半角/全角展開、ライブ変換デバウンス、部分確定・安定確認・`previousRightID` 継続、`CommitUndo`） | Swift 版 `VimeuInputTests` / `VimeuIMETests` 相当の全状態遷移・境界テストを xUnit でパスすること。 |
| **Phase 4: ホスト & 調整 UI** | `Vimeu.Ipc`、`Vimeu.Host`（Named Pipe サーバー + WPF 調整ウィンドウ + トレイ）、`vimeu-preview` | TSF 未登録の状態で `vimeu-preview` から調整ウィンドウを開き、単語・共起・接続の編集 → TSV 保存 → 即時再変換・コスト棒グラフ更新・ライト/ダーク表示が完結すること。 |
| **Phase 5: Windows TSF 統合** | `Vimeu.Tsf`（NativeAOT x64/x86 COM DLL + Direct2D 候補パネル）、`vimeu-reg` | Windows の入力メソッドとして登録し、メモ帳・エクスプローラ等でローマ字入力・ライブ変換・候補選択・部分確定・`Ctrl+;` 調整起動・Backspace 再変換が動作すること。 |
| **Phase 6: アプリ別互換・インストーラ** | Chrome / Edge / VS Code / Windows Terminal / UWP アプリ / 管理者権限アプリでの実機検証と微調整、配布パッケージ作成 | 主要アプリでのキャレット位置追従・再変換挙動（`docs/client-quirks-windows.md` 記録）・AppContainer 接続・メモリリークなしを確認。 |

---

## 6. 実装着手前の確認事項（意思決定ポイント）

以下の 4 点について方針を確認できれば、直ちに Phase 1（ソリューション作成・`Vimeu.Dict` / `vimeu-dictbuild` 実装）へ着手できます。

1. **プロセス構成**: 本設計の **「極薄 NativeAOT TSF DLL (`VimeuTip.dll`) + 単一常駐ホスト (`VimeuHost.exe`)」** 構成で進めてよいか。
2. **調整ウィンドウの UI フレームワーク**: 外部 NuGet 依存ゼロで Windows 11 Fluent テーマ・高速仮想化が使える **`.NET 10 標準 WPF`** でよいか（WinUI 3 等の希望があるか）。
3. **Windows 特有のキー割り当て**:
   - 全角スペース入力を Windows 標準の **`Shift + Space`** に割り当てる（その場合、Converting 中の `Shift + Space` は「前候補」と「確定＋全角スペース」のどちらを優先したいか）。
   - IME ON/OFF キー（`半角/全角`, `Alt+~`, `変換`/`無変換`）の挙動にこだわり（例: 自作キーボード・薙刀式や単打英数/かな切替との併用前提など）があるか。
4. **対応アーキテクチャ**: 開発・主対象は **Windows 11 x64（＋WOW64 32bit アプリ用 `win-x86` DLL）** とし、ARM64 ビルド対応も視野に入れる形でよいか。

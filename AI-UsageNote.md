# AI による利用・実装メモ

## 設定の探索と起動

`--config`、環境変数 `SHOJI_CONFIG`、既定パスの順で設定を選びます。

- `--dev` の既定はビルド元の `dotnet/ShojiWM.Example/ShojiWM.Example.csproj` です。
- 通常起動では `$XDG_CONFIG_HOME/shojiwm/dotnet/Config.csproj` を優先し、なければ
  同じディレクトリの `Config.dll` を読みます。`XDG_CONFIG_HOME` が絶対パスでなければ
  `$HOME/.config` を使います。DLL 配置時は同じディレクトリの依存ファイルもコピーするため、
  TS 版の設定とはディレクトリを分けています。

開発時はリポジトリのルートで次のように起動できます。

```sh
dotnet build dotnet/ShojiWM.Runtime/ShojiWM.Runtime.csproj -c Release
cargo run -- --dev
```

通常起動時は `--runtime-dir` で `ShojiWM.Runtime.dll` を含むディレクトリを指定できます。
`--decoration-runtime` で bootstrap DLL を指定した場合はそちらを優先します。

## C# だけでデスクトップを設定する

[DesktopConfig.cs](dotnet/ShojiWM.Desktop/DesktopConfig.cs) は、標準装飾付きのフローティング WM として使える設定例です。
リポジトリのルートで次のように起動します。設定のビルドと再読み込みには .NET 10 SDK が必要です。

```sh
dotnet build dotnet/ShojiWM.Runtime -c Release
TERMINAL=foot cargo run -- --dev --config "$PWD/dotnet/ShojiWM.Desktop/ShojiWM.Desktop.csproj"
```

`TERMINAL` はインストール済みの端末の実行ファイル名または絶対パスにします。
引数を指定する場合は設定内の `ProcessSpec.Exec` に分けて渡します。
キーやワークスペースを変えるには `DesktopConfig.cs` を編集し、Super+Shift+R で再読み込みします。

| 操作 | キー |
|---|---|
| 端末を起動 | Super+Return |
| ワークスペースを選択 | Super+1〜4 |
| ウィンドウを指定したワークスペースに移動し、現在の画面に留まる | Super+Shift+1〜4 |
| 表示中の次のウィンドウにフォーカス | Super+Tab |
| 最大化を切り替え | Super+M |
| 全画面を切り替え | Super+F |
| ウィンドウを閉じる | Super+W |
| 移動・リサイズ | Super+左ドラッグ・右ドラッグ |
| WM を終了 | Super+Shift+Q |

フォーカス中の窓がないときは、現在のワークスペースに新しい窓が初めて表示された時点でフォーカスを要求します。
プレビューや再読み込みで復元した窓には、この要求を送りません。
再読み込み時には選択中のワークスペースと各ウィンドウの割り当てを引き継ぎます。
ワークスペースは全出力で共通の1グループです。パネルやランチャーは自動起動しません。
必要な常駐アプリは `Configure` 内の `config.Process.Service` で登録できます。

### 対応範囲と制約

- 設定は C# だけで記述できます。起動と描画には Rust の ShojiWM と .NET ランタイムを使います。
- 標準の `AppIcon` はクライアントのアイコンを表示します。ノードごとに別の画像を使う場合は `Image` を指定します。
- 上流の winit ではレイヤーとポップアップの `Replace` に入力画像が渡りません。背景効果の `Behind` は仮想画面で検証しています。
- パネルや壁紙がない状態で最後の窓を閉じると、winit ではクライアントの正常終了後も直前の画像が残ることがあります。[上流の描画処理](ShojiWM/src/shojiwm_lib/src/backend/winit.rs) は描画要素がないフレームを送出しません。
- 空文字への変更で以前の文字が残る場合は、ラベル自体をツリーから外してください。
- 仮想画面の検証は単一出力の Wayland とソフトウェア描画が対象です。XWayland、複数出力、実機の入力機器と GPU での動作は未検証です。

## 上流と同じ標準装飾を使う

[上流の標準装飾](ShojiWM/packages/shoji_wm/src/default-composition.tsx) は、C# では次のように選べます。

```csharp
using ShojiWM;

public sealed class Config : IWindowConfig
{
    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) =>
        DefaultWindowComposition.Render(window);
}
```

タイトルバーにアプリアイコン、タイトル、閉じるボタンを表示します。
フォーカスに応じて枠とタイトルの色が変わり、閉じるボタンはホバー中と押下中で色が変わります。
閉じる操作はコンポジターが直接処理します。
クライアント装飾モードではクライアント領域だけを返します。
ただし、クライアントの希望と設定済みのモードが両方ともサーバー装飾ならタイトルバーを表示します。

## 非同期 reload

`--config=/path/to/Config.csproj` を指定すると、起動時と reload 時に C# をコンパイルし、
プロジェクトと同名の `Config.dll` を読みます。`AssemblyName` がプロジェクト名と異なる場合は
`--dotnet-project=/path/to/Config.csproj --config=/path/to/Custom.dll` のように出力名も指定します。

`Super+Shift+R` による reload は upstream の非同期 API を使います。
コンパイルと DLL の退避はバックグラウンドで進み、その間も旧設定が応答します。
完了を `RuntimeHost` の `ReloadReady` で通知し、compositor の反映時点で新 assembly を
ロード・検証・切り替えます。失敗時は旧設定を維持し、再度 reload できます。
準備中の reload 操作は一つにまとめ、終了時はビルドをキャンセルして worker を join します。

初回起動の `preload()` は同期処理です。managed configuration の初期化・検証・切り替えも
反映時点の同期処理ですが、reload の C# コンパイルは compositor thread で実行しません。

### reload 時の状態継承

`IWindowConfig` の `OnPersist` で旧設定の値を保存し、新しい設定の `OnEnable` で復元できます。
次の例で `count` は `Configure` で作成した `ISignal<int>` フィールドです。

```csharp
public void OnPersist(RuntimePersistEvent state) =>
    state.Persist("count", count.Peek());

public void OnEnable(RuntimeEnableEvent state)
{
    if (state.IsReloading && state.Has("count"))
        count.Value = state.Restore<int>("count");
}
```

- 初回は `Reason` が `"initial"` で、保存内容は空です。reload では `"reload"` です。
  `OnEnable(RuntimeEnableEvent)` を実装しない場合は従来の `OnEnable(string)` が呼ばれます。
- 同じキーへの保存は上書きです。`Delete(key)` で削除できます。未登録時の `Restore<T>` は
  `default(T)` を返します。`null` やゼロを保存した状態との区別には `Has(key)` を使います。
- 受け渡すのはメモリ上の UTF-8 JSON です。保存内容は次の候補にだけ渡り、終了後には残りません。
  次回以降も必要な値は毎回保存してください。C ABI の変更はありません。

TS 版の `onDisable` の保存処理を、C# 版では候補の有効化前に `OnPersist` で行います。
候補が棄却されると旧設定が引き続き動作するため、`OnPersist` は状態の読み取りに使い、
タイマーの停止や購読解除は `OnDisable` で行ってください。
保存時の例外はログに記録し、途中まで保存した値を破棄して空の状態で続行します。
復元時の例外は候補の初期化失敗となり、旧設定を維持します。

設定 DLL 内で定義した型には `System.Text.Json.Serialization` のソース生成を使います。
リフレクションの型情報が旧設定のアンロードを妨げるためです。例えば次の型を設定プロジェクトに置きます。

```csharp
internal sealed record LayoutState(string Workspace, int Columns);

[JsonSerializable(typeof(LayoutState))]
internal partial class ConfigJson : JsonSerializerContext;
```

保存には `state.Persist("layout", layout, ConfigJson.Default.LayoutState)`、
復元には `state.Restore("layout", ConfigJson.Default.LayoutState)` を使います。
設定の型を変更する場合は、保存キーにバージョンを含めると異なる形式を区別できます。

## Native transport ABI v37

v37 では `WireUpdates.RuntimeDirty` でランタイム全体の更新を通知します。
Rust と .NET の両方を再ビルドしてください。

v36 では `WireUpdates.ProcessEntries` に実行中のプロセス登録の更新を追加しました。
未指定の場合は登録を維持し、指定した場合は一覧全体を置き換えます。
Rust と .NET の両方を再ビルドしてください。

v35 では `SWMLifecycleEnable` に enable 時点の `WAYLAND_DISPLAY` と `DISPLAY` を渡します。
preload 後に compositor が割り当てた表示先を `Configure` の `config.Env.Get` と
既定の IPC ソケット名に反映します。Rust と .NET の両方を再ビルドしてください。

v34 では `WireManagedWindow.Managed` を追加しました。通常の装飾でも
配置管理を有効にせずに変形を渡せます。Rust と .NET の両方を再ビルドしてください。

v33 では `WireUpdates.WindowScopes` にウィンドウごとの更新範囲を追加しました。
Rust と .NET の両方を再ビルドしてください。

v32 では `SWMInitialize` に compositor の時刻を取得する関数を追加しました。
`WireUpdates.Animating` で次のフレームを要求し、`SchedulerTickSnapshot.FrameOnly` で
通常の poll や IPC を処理せずに補間を進めます。Rust と .NET の両方を再ビルドしてください。

v31 では `EvaluateResult` に `BaseTreeId` と `Replacements` を追加しました。
Rust と .NET の両方を再ビルドしてください。スタイルと関連する Wire 型を
値で比較するため、`Style` と `WireStyle` などを record に変更しました。
`WireStyle` を直接継承する独自の型も record にする必要があります。

v30 では `SWMInitialize` に IPC 用の wake 関数を追加しました。Rust と .NET の両方を再ビルドしてください。
受信時と非同期処理の再開時に `RuntimeHost.wake()` で scheduler tick を要求します。
通常の poll が未登録でもホストスレッドで処理されます。

v29 では `WireUpdates` に省略可能なデバッグ設定を追加しました。
Rust と .NET の両方を再ビルドしてください。

v28 では `WireUpdates` にキーバインド一覧を追加し、`SWMInitialize` で Rust の検証関数を渡します。
関数はホストのスレッドで shutdown まで使用し、UTF-8 の入力は呼び出し中だけ借用します。
Rust と .NET の両方を再ビルドしてください。

v27 では `SwmEvaluateCachedInput` と `EvaluateResult` の末尾に 64 bit の `TreeId` を追加しました。
Rust と .NET の両方を再ビルドしてください。ID は設定世代内で採番し、0 は再利用不可です。
同じウィンドウの前回の ID が双方で一致し、今回の評価でも変わらなければ、
`SWMEvaluateCached` はツリーのポインターを NULL にして返します。
効果、コマンド、設定更新は引き続き反映されます。
全評価とプレビューでは常にツリーが必要です。

Rust ↔ .NET の実行時通信は、操作別 `SWM*` unmanaged export に移行しました。
JSON invoke、requestId、ExternalRuntimeRequest/Response は廃止しています。
公開設定モデルの JSON converter とテスト fixture は引き続き別用途で使用します。
upstream と generic runtime injection の境界は変更していません。

各 export は `ConfigurationHost` → `RuntimeSession` の対応する typed method を
直接呼びます。operation enum、汎用 Handle、request/response union は使用しません。
Rust も名前付き function pointer を直接呼び、channel は Rust-owned データを持つ
job の転送だけを担います。共通 helper は thread・例外・arena の処理に限定しています。
v5 で operation 別 input/result の signature を変更しました。v6 では例外診断と
NULL failure arena の契約を更新したため、旧 version とは非互換です。

ABI は 64-bit pointer を前提とし、hostfxr の delegate 取得前に version を照合します。
`tools/NativeAbi.schema.json` は外側リポジトリが所有する明示的な ABI manifest です。
既存の `generate` / `generate --check` が C#・Rust DTO と共通の layout 検証を生成します。
生成には .NET SDK と `rustfmt` が必要です。upstream DTO の layout は ABI に使用しません。
`tools/NativeOperationGenerator.cs` の明示的な定義から、operation 別 struct、Read/Write、
直接呼び出す entry point を生成します。`generate` / `generate --check` の対象です。
managed FFI は `dotnet/ShojiWM.Runtime/Ffi/`、生成物はその `Generated/` 配下です。
`Generated/` と `src/bridge/native_generated.rs` は Git 追跡対象外です。clean checkout では
Rust build の前に `dotnet run --project tools/ShojiWM.Tools.csproj -- generate` を実行します。
`validate` は生成から行います。.NET build でも project dependency が生成器を実行します。
arena・特殊 scalar の変換・host の所有権管理は手書きで維持します。
Rust 側 operation root は `native.rs`、補助型は `arena.rs` に定義しています。

入力は Rust-owned request を channel で runtime thread に移動し、その thread で作った
一時 arena の borrowed view として渡します。.NET は入力を managed 値にコピーします。
結果はサイズ計算と書き込みの二回走査で、8-byte alignment の単一 contiguous allocation に
配置します。文字列は UTF-8 pointer + byte length、nullable は NULL、bool は 0/1 byte、
enum は検証付き u32 tag です。managed pointer、pin、結果用 GCHandle は使用しません。
Rust は範囲・alignment・負の length・overflow・UTF-8・tag・深度を検証し、owned 値に
変換します。RAII が成功・失敗とも `SWMArenaFree` を一回呼び、foreign pointer は
runtime thread の外へ出ません。allocator が返す arena base 自体の allocation provenance は
FFI 契約に依存します。範囲検査は任意の虚偽 base address の可読性まで保証しません。

status は 0=成功、1=設定/runtime semantic failure、2=host failure、4=invalid input です。
例外型による status の判定はせず、処理段階の分類のみを維持します。
managed 側の分類は `NativeFailureStatus` enum で扱い、ABI の `Status` は `int` に変換します。
各 export は一つの例外境界で `Exception.ToString()` を返します。診断は最大4096文字です。
診断 arena も構築できない failure は元の status と NULL arena を返します。
payload を返さない `SwmStatusResult` の成功は `status=0, arena={NULL,0}, error=NULL`
です。managed/native の allocation はなく、Rust はこの正規形で `SWMArenaFree` を呼びません。
payload を持つ成功と error arena は従来どおり検証・decode 後に一回 free します。
Rust は診断が取得できなかった旨を補い、元の分類を保持します。
semantic failure は host を停止せず、host/ABI failure は従来どおり restart required として扱います。
入力・結果 arena は最大 8 MiB、浮動小数点の NaN/Infinity は拒否します。native graph は最大 depth 64、managed composition は
最大 depth 30 です。構築途中の失敗でも builder が未公開 allocation を解放します。

`WireProps.Icon` に値を渡すと未対応のエラーになります。ウィンドウのアイコンには `AppIcon` を使います。
ABI に JSON blob を埋め込む経路はありません。対応拡張時は native representation と
manifest を更新し、互換性のない layout 変更時は双方の ABI version を更新してください。
reload の candidate/commit/abort、delegate ID の generation 分離、collectible ALC unload の
検証は維持しています。arena は generation に依存しない native 値のみを保持します。

比較測定は次で実行できます。

```bash
dotnet run --project dotnet/ShojiWM.Tests/ShojiWM.Tests.csproj -c Release -- --measure
```

テスト専用の旧 JSON transport oracle と native transport の response cost、および
managed evaluation を含む往復を測定します。managed allocation bytes、native allocation
回数・bytes、平均 latency を出力します。compositor/Rust decoder を含む end-to-end benchmark
ではありません。1 / 128 / 512 nodes・strings・actions を比較し、CI に速度閾値は設けません。
native response allocation が一回であることは回帰テストでも検証します。
数値は JIT・負荷・環境に依存します。

## 開発時の自動 reload

`--dev` 指定時は手動 reload に加えて、保存時にも再読み込みします。
設定が `.csproj` の場合や `--dotnet-project` 指定時は、プロジェクトのあるディレクトリ以下の
`.cs`、`.csproj`、`.props`、`.targets`、`.resx` を監視します。
`bin`、`obj`、`.git`、`.vs`、`node_modules`、`target` とシンボリックリンクは
走査しません。外部の参照プロジェクトを変更した場合は手動で reload してください。
ビルド済み DLL を設定に使う場合は DLL 本体だけを監視します。

250 ms 間隔でファイル名・更新時刻・サイズ・inode を比較し、変化が止まったら
準備を始めます。コンパイル中や反映待ちの追加保存は次回の走査で検出します。
コンパイル失敗後は修正を保存すると再試行します。手動 reload と同じく
`ReloadReady` で compositor に通知し、反映時にだけ世代を切り替えます。

`validate` の [ランチャー統合テスト](tests/runtime.rs) では、開発モードで
`ShojiWM.Desktop.csproj` をビルドし、2つの窓を別々のワークスペースに割り当てて設定を再読み込みします。
再読み込み前後と切り替え後の各窓について、所属先、表示状態、入力の可否を確認します。

## 仮想画面での統合検証

Linux で `Xvfb`、`xdotool`、`weston-simple-shm` を PATH に用意し、Mesa のソフトウェア描画と
英字フォント、通常のビルド環境が使える状態で実行します。Cargo は `--locked --offline` を使います。

```sh
dotnet run --project tools/ShojiWM.Tools.csproj -- validate-nested
```

通常の検証後に、同じ仮想画面で `ShojiWM.Desktop` を起動します。
`TERMINAL` にテスト用の Wayland クライアントを指定し、キーによる起動と直後のフォーカス表示、ワークスペースの切り替え、
外部からの選択、窓の移動と終了を確認します。最後の窓が閉じた後は、透明なレイヤーを表示して
次の描画に閉じた窓が残っていないことを検証します。

専用の Xvfb と一時ディレクトリで ShojiWM の winit バックエンドを起動し、
`dotnet/ShojiWM.NestedTests` の C# 設定と実際の Wayland クライアントを使います。
キー入力による装飾の色変更、既定の Unix ソケット経由で開始した 64 px の移動の途中と終点、
reload 後の同じ Wayland クライアントの再描画、IPC の再接続、移動後のボタンの
ホバー・押下・クリック結果を画面のピクセルで検証します。
装飾の再構築を保留し、同じシグナルを参照するシェーダーの帯だけが緑からマゼンタに変わること、
別のシグナルで vec2 配列の 2 要素目だけを変更して帯が青に変わり、元に戻せること、
保留中にも配置シグナルで X・Y 座標と幅・高さを更新できること、
移動後の解除でボタンの色も変わり、reload で帯が緑に戻ることを確認します。
設定 DLL と作業ディレクトリを分け、相対パスで読み込んだ SVG とシェーダーの描画、
シグナルによる SVG とラベルの切り替え、ラベル削除、reload 後の初期表示も検証します。
reload 後にオフセットのアニメーションを予約し、直後にシグナルを変更しても予約時の値で
移動すること、チャンネルを指定して取り消すと元の位置に戻ること、再予約で新しい値が使われることを確認します。
移動後に中央を基準に縦横を半分に縮小し、ボタンの当たり判定と、右端を固定して
縦だけ等倍に戻したときの位置を確認します。さらに2つ目のクライアントを重ね、
前面・背面の切り替えと、不透明度 50% で両方の装飾の色が混ざることを検証します。
最後に前面のウィンドウだけを `DefaultWindowComposition` に切り替えます。
閉じる要求は押下時に届くため、押下色を確認する間だけテスト用クライアントを一時停止します。
標準タイトルバーと閉じるボタンの通常・ホバー・押下時の色を画面で確認し、
クリックで対象のクライアントが終了して背面のウィンドウが残ることを検証します。
[Wayland テストクライアント](tests/clients/decoration.rs) は KDE server-decoration と
xdg-decoration v1 で初期設定、クライアントの希望の変更、タイトル変更を試します。
KDE ではモード通知を、xdg-decoration では configure に応答した後の方式を、
`window.Signals.Decoration` の適用済みの方式に応じて描いた帯の色と照合します。
xdg-decoration では希望の解除と reload 後の再交渉も確認します。
[レイヤーのテストクライアント](tests/clients/layer.rs) は透明な wlr-layer-shell の面と
その子の xdg-popup を表示します。同じフレームから両面の背後の色を読み取り、
レイヤーが購読したシグナルの変更ではレイヤーだけが変わること、
ポップアップだけが読むシグナルの変更では全体更新でポップアップの色も変わることを確認します。
また、対象を限定しない `FallbackLast` で全体更新を解除まで保留できること、
reload で両面が再評価されること、閉じると両方の色が消えることを検証します。
プロセス管理は一時ディレクトリで `sh` の子プロセスを起動し、共通・個別の環境変数と
起動回数、`/proc` の PID を調べます。正常・異常終了、キー操作での登録と置換、
reload によるサービスの維持・再起動、セッションと設定世代ごとの一度限りの起動を検証します。
最後に終了キーを送り、プロセス終了と IPC ソケットの削除を確認します。
物理入力デバイス、DRM/KMS、実機 GPU の確認は別途必要です。

## TS runtime との機能対応表

比較基準は upstream `76c8cf2` の [TS 公開 API](ShojiWM/packages/shoji_wm/src/index.ts)、
[イベント](ShojiWM/packages/shoji_wm/src/events.ts)、
[TS 実行処理](ShojiWM/tools/decoration-runtime.ts)、
[compositor アダプター](ShojiWM/src/shojiwm/src/lib.rs) です。
公開 API は C# の記法に合わせ、同じ入力で compositor に届く設定・応答・副作用を比較します。
以下の「一部」は利用できる範囲を括弧内に記載しています。

| 機能 | C# の対応 | 残る実装・検証 |
|---|---|---|
| 起動・終了・reload | 対応（既定設定の探索、enable、disable、失敗時の旧世代維持、開発時監視、世代間の persist / restore） | 仮想画面で reload と終了を確認済み、実機での切り替え確認 |
| key | 対応（実行中の登録・置換・解除、シグナル連動、press / release、ホイール） | 仮想画面で押下・解放、上下スクロール、実行中の置換と reload 後の復元を確認。実機入力は未検証 |
| process / env | 対応（once、service、spawn、実行中の登録・置換、共通・個別の環境変数） | 仮想セッションで再起動方針を確認済み、実デスクトップでの環境変数の公開確認 |
| workspace | 対応（グループ設定、Activate 通知、再設定、ウィンドウ操作） | 仮想画面で ext-workspace による切り替えと reload 後の重なり順を確認済み。複数出力は未検証 |
| input | 対応（共通・機器別設定、追加・変更・削除通知、配列変更） | 実機での入力確認 |
| output | 対応（拡張・ミラー・無効化、設定と変更通知） | 実機でのモード変更確認 |
| cursor / pointer | 一部（テーマ、サイズ、再読込、修飾キー、移動・スワイプの同期・非同期購読、解除、変更ノード・次回実行時刻の通知） | 仮想画面でポインター移動の同期・非同期購読と解除を確認。上流でのノード通知の利用と実機検証が残る |
| window.composition | 一部（ManagedWindow、ShaderEffect、WindowBorder、Box、Label、Button、AppIcon、Image、ClientWindow、FontWeight、Fragment、キー付き子要素、ReactiveChildren、関数コンポーネントとフック、文字列・画像・スタイル・配置のシグナル） | 仮想画面でボタン・背景色・SVG・文字の描画を確認済み、空文字への変更時に残像が出る上流の制約あり |
| window.decoration / event | 一部（装飾方針、評価、プレビュー、クリック、ホバー、押下状態、open、initial configure、first commit、focus、start close、close） | 仮想画面でボタン操作、xdg-decoration と KDE の装飾交渉を確認済み、XWayland は未検証 |
| window の操作と要求 | 一部（移動・リサイズ通知、最大化・最小化・全画面・activate 要求への応答、close、focus などの発行、スナップショットのシグナル、変形と透明度のシグナル追跡） | 仮想画面で平行移動・重なり順・縮小・原点変更・不透明度を確認済み、実機での確認 |
| signals / scheduler / runtime | 一部（ウィンドウ単位の依存追跡・状態、派生値のキャッシュ、Map、読み取り専用シグナルの購読、同期 effect、装飾の再構築抑制、ルート・子要素の依存追跡、変更ノード・配置の通知、C ABI の部分木転送、SchedulerTick、次回実行時刻） | 仮想画面でシグナルによる色変更を確認済み、部分更新の描画負荷測定 |
| animation / effect | 一部（数値シグナルの補間と繰り返し、配置・変形、矩形・オフセット・不透明度のシグナルによるアニメーション予約と取消、装飾シェーダー、余白と更新条件のシグナル、背景・ウィンドウ効果） | 仮想画面で移動の補間とシェーダーの描画を確認済み、実機 GPU での確認 |
| layer / popup | 一部（出力別の効果、ポップアップの不透明領域方針、レイヤー通知、位置・属性のシグナル、作業領域、レイヤー効果のシグナル依存と数値アニメーション） | 仮想画面で両面の背景効果を確認済み。winit の置換描画には上流の制約あり |
| debug | 対応（FPS 表示・プロファイルの変更、reload 時の解除） | 実画面での表示確認 |
| IPC | 対応（Unix ソケット、同期・非同期応答、通知、reload と終了時の接続管理） | 仮想画面で接続と終了時の削除、Linux の統合テストで残存ソケットからの復旧を確認済み |

### 機能追加時の確認項目

- [公開メッセージ](ShojiWM/src/shojiwm_lib/src/runtime_api/message.rs) の request / reply、
  event と [RuntimeHost](ShojiWM/src/shojiwm_lib/src/runtime_api/host.rs) の通知を対応付けます。
  `Unhandled` による既定動作は C# で設定可能になるまでは未対応として扱います。
- TS と C# に同じ設定・イベント列を与え、返信、通知順、対象 ID、再描画範囲を比較します。
  reload の成功・中止・再試行、解除された delegate と旧世代の解放も検証します。
- 設定の宣言は候補の検証中に公開せず、commit 後に反映します。空の設定で旧登録が消えることも確認します。
  TS の persist 相当は旧世代を先に破棄せず、候補に渡すデータだけをコピーする設計が必要です。
- 最後に実 compositor でキー入力、画面・ワークスペース切替、描画、終了を確認します。
  現在の `validate` は実セッションを起動しません。

## キーバインド

`IWindowConfig.Configure` は世代ごとに `OnEnable` の前に呼び出されます。

```csharp
public void Configure(IConfigBuilder config)
{
    config.Key.Bind("terminal", "Super+T", () => config.Process.Spawn(ProcessSpec.Exec("kitty")));
    config.Key.Bind("overview", "Super", ShowOverview, KeyPhase.Release);
}
```

同じ ID は最後の登録が有効です。同じキーの押下と解放を別々に扱う場合は ID を分けます。
修飾キー単体は Release、ホイールは Press を指定します。ホイールの方向は
`WheelScrollUp`、`WheelScrollDown`、`WheelScrollLeft`、`WheelScrollRight` です。
上流ではホイールのショートカットとタッチパッドの連続スクロールを区別します。
解放時にも修飾キーを照合するため、次の例で `stop` が呼ばれるのは Super を押したまま
j を離した場合です。

```csharp
var lastPhase = config.Signals.Create(KeyPhase.Release);
config.Key.Bind("start", "Super+j", () => lastPhase.Value = KeyPhase.Press);
config.Key.Bind("stop", "Super+j", () => lastPhase.Value = KeyPhase.Release, KeyPhase.Release);
var zoom = config.Signals.Create(1d);
config.Key.Bind("zoom-in", "Super+WheelScrollUp", () => zoom.Value += .1);
config.Key.Bind("zoom-out", "Super+WheelScrollDown", () => zoom.Value -= .1);
```

キーやボタンなどのコールバック内でも `Bind` で登録・置換できます。
C# では `config.Key.Unbind("terminal")` で解除でき、未登録なら `false` を返します。
コールバックの成功時に ID 順の全一覧を一度通知します。無効なショートカットは
実ホストの `Bind` で `ArgumentException` になり、例外がコールバックの外へ出ると変更を破棄します。

次の例ではシグナルを更新するたびに同じ ID の割り当てが変わります。
`Effect` の購読を解除しても最後の登録は残るため、不要になったら `Unbind` も呼びます。

```csharp
var shortcut = config.Signals.Create("Super+T");
config.Signals.Effect(() => config.Key.Bind("terminal", shortcut.Value,
    () => config.Process.Spawn(ProcessSpec.Exec("kitty"))));
config.Key.Bind("switch", "Super+F2", () => shortcut.Value = "Super+Return");
```

ABI v7 で `SWMReadConfiguration` と `SWMInvokeKeyBinding` を追加しました。
Rust は候補のショートカットを upstream のパーサーで検証し、commit 後に全登録を
`RuntimeHost` へ通知します。空の一覧は旧登録を削除します。失敗した候補の登録は公開しません。

## IPC

`Configure` 内で `config.CreateIpcServer()` を呼ぶと、上流と同じ
`$XDG_RUNTIME_DIR/shojiwm-$WAYLAND_DISPLAY.sock` で待ち受けます。
未設定時はそれぞれ `/tmp`、`wayland-0` です。引数で別のパスも指定できます。
Linux で前回の終了時にソケットが残った場合、起動時に同じパスで待受を再開できます。
復旧対象は実効ユーザーが所有する単一リンクのソケットです。`statx` で種類と所有者を調べ、
`/proc/net/unix` に同名の使用中のソケットがなく、接続が拒否されたときだけ削除を試みます。
通常ファイル、シンボリックリンク、使用中のソケットと競合した場合は起動を中止します。
複数のプロセスがパスを書き換えられる場所を避け、専用のランタイムディレクトリを推奨します。

同じ設定ホスト内の reload は待受ソケットを引き継ぎます。Linux では元のパスが消えていれば
新たに待受を開始し、別のファイルに置き換わっていれば reload を中止します。
終了時もデバイス番号と inode が元のソケットに一致する場合に削除します。

```csharp
var ipc = config.CreateIpcServer();
ipc.Handle("echo", (args, client) => {
    client.Send("received", args);
    return args;
});
ipc.HandleAsync("delayed", async (args, client, token) => {
    await Task.Delay(100, token);
    return args;
});
config.Key.Bind("notify", "Super+F8", () =>
    ipc.Broadcast("clients", System.Text.Json.JsonSerializer.SerializeToElement(ipc.ClientCount)));
```

UTF-8 の JSON を改行で区切ります。`{"id":1,"method":"echo","params":"hello"}` に対して、
上の例では送信元に `{"event":"received","payload":"hello"}` と `{"id":1,"result":"hello"}`
が順に届きます。`id` を省略すると応答はありません。未登録メソッドや例外は `error` で返します。
同じメソッドを再登録すると最後の登録が有効です。引数と戻り値は `JsonElement?` です。

- `HandleAsync` の通常の await は設定スレッドで再開します。設定 API を呼ぶ処理では
  `ConfigureAwait(false)` を避けてください。終了時にキャンセルできるよう渡された token を使用します。
- `Close()` または `Dispose()` で停止します。reload 成功時と shutdown 時にも自動で停止し、
  旧クライアントを切断します。候補を破棄したときは以前の接続を維持します。
- ソケットの権限は 0600 です。サーバーごとに最大 64 接続、同時処理 128 件、1 行 1 MiB までです。
  送信待ちが 64 件または 4 MiB を超えるクライアントは切断します。

## デバッグ設定

`Configure` で初期値と切り替え操作を登録できます。

```csharp
config.Debug.FpsCounter = true;
config.Key.Bind("fps", "Super+F10", () => config.Debug.FpsCounter = !config.Debug.FpsCounter);
config.Key.Bind("profile", "Super+F11", () => config.Debug.Profile = !config.Debug.Profile);
```

既定値はどちらも `false` です。従来の `IWindowConfig.DebugConfig` は `OnEnable` の後に読み、
`config.Debug` で明示した項目を優先します。実行中はコールバックの終了時に変更があれば
両方の値をまとめて通知します。reload が成功すると、新設定で省略した項目はオフに戻ります。

## プロセス管理

`Configure` で `config.Process.Once("setup", ProcessSpec.Exec("setup-tool", "--init"))` や
`config.Process.Service("bar", ProcessSpec.Exec("waybar"))` を登録できます。
同じ ID の最後の登録が有効です。既定では Once はセッションごとに一度、
Service は終了時に再起動し、設定が変わらない reload では維持されます。
実際の起動と監視は upstream が担当します。

キー操作など実行中のコールバックからも `Once` と `Service` を登録できます。
例えば次の設定ではキーを押すと同じ ID のサービスを別のコマンドに切り替えます。

```csharp
config.Process.Service("bar", ProcessSpec.Exec("waybar"));
config.Key.Bind("compact-bar", "Super+F11", () =>
    config.Process.Service("bar", ProcessSpec.Exec("waybar", "-c", "compact.json") with { WorkingDirectory = "." }));
```

1 回のコールバック内の登録をまとめ、成功時に全件を通知します。例外で中断した変更は破棄します。
上流は登録一覧を受け取るたびに設定世代を進めるため、実行中の登録でも
`RunPolicy.OncePerConfigVersion` と `ReloadPolicy.AlwaysRestart` の対象が再起動します。
`Spawn` だけの呼び出しでは世代は進みません。
`RestartPolicy.OnFailure` は異常終了時、`OnExit` は終了時に再起動し、
`Never` は同じ設定世代の間は再起動しません。

`ProcessSpec.Exec` は引数をそのまま渡し、`ProcessSpec.Shell` はシェルを使います。
`with { WorkingDirectory = "work", Environment = new Dictionary<string, string> { ["LANG"] = "ja_JP.UTF-8" } }`
で個別設定できます。相対パスの基準は元の csproj または DLL があるディレクトリです。
`Spawn` は設定初期化、ライブ描画、キーやボタンのコールバックから呼び出せます。
reload 候補の検証用プレビュー中の要求は破棄し、reload 候補の初期化で発生した要求は commit まで保留します。
ABI v8 で設定・描画・キー・ボタンの結果にプロセス情報を追加したため、Rust と .NET の両方を再ビルドしてください。

## 共通環境変数

`Configure` やキー・ボタンのコールバックから `config.Env.Set("EDITOR", "nvim")`、
`Unset`、`Get`、`Apply` を使えます。`Apply` の値が null の場合は削除します。
`Publish(["EDITOR"])` で選択したキーを、`Publish()` で現世代で設定した全キーを
アクティベーション環境にも公開するよう要求します。

ABI v9 ではプロセス起動と環境変数の変更を同じ応答に格納します。
`Get` は処理中の値も参照しますが、実際の変更は成功時に `RuntimeHost` を通じて
プロセス設定より先に適用します。reload 候補の検証用プレビューや破棄された候補からは公開しません。
reload 後も以前の世代が設定した値は明示的に変更・削除するまで引き継ぎます。

## Workspace

`Configure` でグループと切り替え要求のハンドラーを登録します。例では
現在の ID を保持し、要求を受けると `Reconfigure` で最新の設定を通知します。

```csharp
var active = "main";
config.Workspace.Configure(() => [
    new WorkspaceGroup("desk", ["DP-1"], [
        new Workspace("main", "Main") { Active = active == "main" },
        new Workspace("work", "Work") { Active = active == "work" }
    ])
]);
config.Workspace.Activated += request => {
    if (request.GroupId is not null and not "desk") return;
    if (request.WorkspaceId is not ("main" or "work")) return;
    active = request.WorkspaceId;
    config.Workspace.Reconfigure();
};
```

`Reconfigure` はワークスペースの状態をクライアントに通知します。
表示するウィンドウは設定側で制御します。[検証用の設定](dotnet/ShojiWM.NestedTests/NestedConfig.cs)
では選択中の ID をシグナルに格納し、`ManagedWindow.Signals.Visible` に
`activeWorkspace.Map(id => id == "main")` を指定します。

`validate-nested` では [Wayland クライアント](tests/clients/workspace.rs) から
`ext-workspace-v1` で切り替えを要求し、`done` 通知時に選択中の ID を照合します。
仮想画面でもウィンドウの非表示と再表示、reload 後に 2 枚のウィンドウをまとめて
切り替えて戻したときの重なり順を確認します。

ABI v10 の `SWMWorkspaceActivate` はリスナーの有無とウィンドウ操作を返します。
グループの変更は `RuntimeHost` に送ります。reload 後に登録がなくなると
空のグループ一覧を送り、旧世代のリスナーを解放します。

## 入力デバイス

`Configure` で入力設定を登録します。キーは `config.Input.Current` のデバイス ID です。

```csharp
config.Input.Configure(devices => new() {
    Global = new() {
        Keyboard = new() { Layout = "jp", RepeatRate = 30, RepeatDelay = 300 },
        Touchpad = new() { TapToClick = true }
    },
    Device = new() {
        ["keyboard"] = devices.ContainsKey("keyboard") ? new() { Keyboard = new() { Layout = "us" } } : null
    }
});
config.Input.Changed += change => Console.WriteLine(change.Added.Count);
config.Input.LayoutChanged += layout => Console.WriteLine(layout.Name);
```

ABI v11 から、初期化と reload 候補の検証時に最新の接続情報を渡します。
実行中の変更は次の要求または scheduler tick でまとめて処理します。
`Changed` の `Added`、`Changed`、`Removed` は ID ごとの辞書です。
設定結果が変わらない場合は再送を省き、`Reconfigure()` で明示的に再送できます。

## ディスプレイ

`Configure` で接続情報から出力ごとの設定を返す関数を登録します。
ABI v12 から、出力が一台以上あるときに評価し、結果が変われば再通知します。

```csharp
config.Output.Configure(state => new Dictionary<string, OutputConfig?> {
    ["DP-1"] = new OutputConfig.Extend {
        Resolution = OutputResolution.Exact(2560, 1440, 144),
        Position = OutputPosition.At(0, 0),
        Scale = 1.25
    },
    ["DP-2"] = new OutputConfig.Mirror("DP-1"),
    ["HDMI-A-1"] = new OutputConfig.Disabled(),
    ["DP-3"] = null
});
```

`state.Connected` は接続中の全出力、`state.Outputs` は有効な出力です。
`OutputResolution.Best` と `OutputPosition.Auto` で自動選択もできます。
upstream は辞書の指定項目だけを更新します。以前の設定を削除するには
対象の名前に null を指定します。`config.Output.Changed` は追加・変更・削除を通知し、
`config.Output.Reconfigure()` は明示的に再評価と再送を行います。

### カーソルとポインターの修飾キー

ABI v13 から、`Configure(IConfigBuilder config)` や実行中のコールバックで指定できます。

```csharp
config.Cursor.Configure("Adwaita", 32);
config.Pointer.BindWindowMoveModifier("Super");
config.Pointer.BindWindowResizeModifier("Super+Shift");
config.Key.Bind("cursor-reload", "Super+F5", config.Cursor.Reload);
```

サイズは 1〜512、既定は 24 です。`Reload()` は現在のテーマとサイズを再適用します。
未設定時は `XCURSOR_THEME` と `XCURSOR_SIZE` を参照し、既定値は `default` と 24 です。
設定と再読込のどちらでも、両環境変数を公開してからカーソルを更新します。
修飾キーは実行中に片方だけ変更できます。設定ファイルの reload で省略した割り当ては解除されます。

### ポインター移動とスワイプの購読

ABI v14 から `config.Events` で同期・非同期の購読と解除ができます。
下の例では `Configure` 内で、ウィンドウ上の最初の移動とスワイプ終了を記録します。

```csharp
void OnMove(ShojiWM.Wire.PointerMoveEventSnapshot motion)
{
    if (motion.Target.WindowId is not { } id) return;
    Console.WriteLine(id);
    config.Events.PointerMove -= OnMove;
}
config.Events.PointerMove += OnMove;
config.Events.GestureSwipeAsync += async swipe =>
{
    if (swipe.Phase == ShojiWM.Wire.GestureSwipePhaseSnapshot.End)
        await Console.Out.WriteLineAsync($"Swipe {swipe.Fingers}");
};
```

`PointerMove` と `GestureSwipe` は同期応答です。長い処理は入力を遅らせます。
`PointerMoveAsync` と `GestureSwipeAsync` は `ValueTask` を返し、登録順に実行します。
通常の `await` 後もホストのスレッドに戻ります。設定を操作する場合は
`ConfigureAwait(false)` や別スレッドに処理を移す方法を避けてください。

`validate-nested` では起動後に両方の移動イベントを登録し、Ctrl を押しながら
クライアント上でポインターを動かします。対象ウィンドウの ID、出力名の有無、修飾キーと
移動方向で処理を分け、左移動では同期処理、右移動では `await Task.Yield()` 後の
非同期処理で装飾の色が変わることを確認します。解除後に同じ操作を繰り返し、
該当するコールバックの実行回数が増えないことも確認します。

非同期の保留枠は上流と同じく移動・スワイプで一つです。最新の入力で上書きしますが、
スワイプ終了・キャンセルを後続の移動では上書きしません。同期処理と競合すると
非同期の入力は破棄される場合があります。設定の反映と終了は実行中のコールバックを
待つため、必ず完了する処理にしてください。世代切り替え時に旧購読を破棄します。

### ウィンドウのライフサイクル

ABI v15 から `config.Events` でウィンドウの通知を購読できます。

```csharp
config.Events.Open += window => Console.WriteLine(window.Id);
config.Events.InitialConfigure += window => Console.WriteLine(window.Rect);
config.Events.Focus += (window, focused) => Console.WriteLine(focused);
config.Events.FirstCommit += window => Console.WriteLine(window.Title);
config.Events.StartClose += window => window.SetCloseAnimationDuration(150);
config.Events.Close += window => Console.WriteLine(window.Id);
```

初期サイズの評価では初回に Open、InitialConfigure、Focus の順で通知し、
最初の本描画で FirstCommit を通知します。初期サイズの評価がなければ
Open、Focus、FirstCommit の順です。以降の Focus は状態が変わった場合に限ります。
通常の初期サイズ評価では設定変更を反映します。クリック処理は本描画で登録します。
reload 候補の検証用プレビューでは通知と設定変更の公開を行いません。

StartClose の猶予時間はミリ秒単位です。既定は 0 で直ちに `FinalizeClose` を返します。
正の値なら SchedulerTick で期限を監視し、期限到達時に一度だけ返します。
猶予時間のみを設定しても見た目は変化しません。Close で状態を破棄し、
既存の `IWindowConfig.OnWindowClosed` も呼び出します。

### ウィンドウ操作の要求

ABI v16 から、`config.Events` の各イベントで対象と要求内容を受け取れます。

```csharp
config.Events.WindowMaximizeRequest += (window, request) =>
{
    if (request.Maximized) window.Maximize();
    else window.Unmaximize();
};
config.Events.WindowActivateRequest += (window, request) => window.Focus();
```

`WindowMinimizeRequest` と `WindowFullscreenRequest` も同様です。
購読すると操作を発行しない場合でも処理済みとなります。購読がなければ未処理を返します。
この4種類は初回描画前でも対象の情報を更新し、Open と Focus を通知できます。
`WindowMove` と `WindowResize` は既知のウィンドウに限り、操作の段階、移動量、
開始時と現在の座標・矩形などを渡します。終了済みの ID に届いた通知は未処理を返します。

### 装飾方針

ABI v17 から `IWindowConfig.DecorationPolicy` でウィンドウごとの装飾方式を選べます。
既定は `Server` です。次の例は交渉可能な場合にクライアントの希望を優先します。
型は `ShojiWM.Wire` 名前空間にあります。

```csharp
public WindowDecorationModeSnapshot DecorationPolicy(
    WaylandWindowSnapshot window, WindowDecorationPolicyContextSnapshot context)
    => context.CanNegotiate && context.ClientPreference is { } mode
        ? mode : WindowDecorationModeSnapshot.Server;
```

`context.Protocol` と `context.Reason` でプロトコルや判定理由を参照できます。
このメソッドにはウィンドウ操作のないスナップショットを渡します。

上流の `COMPOSITOR.window.decoration.configure` に対応する
`config.ConfigureDecoration` では、判定用の `WaylandWindow` が使えます。

```csharp
config.ConfigureDecoration((window, context) =>
    context.CanNegotiate && window.Signals.AppId.Value == "example"
        ? context.ClientPreference ?? WindowDecorationModeSnapshot.Server
        : WindowDecorationModeSnapshot.Server);
```

登録済みの場合は `IWindowConfig.DecorationPolicy` より優先します。キー操作などの
コールバックからも置換でき、次に compositor が方針を問い合わせたときから有効です。
判定用の `window.Signals` と `window.State(key)` は同一 ID の判定間で保持し、
通常の描画状態とは分けて管理します。判定は `Open` や `FirstCommit` を発生させません。
判定中の `Close()` や `Focus()` などの操作は例外になります。判定用の状態は
ウィンドウの終了通知または設定世代の終了で解放します。

### 周期タイマー

ABI v18 から `config.Scheduler.CreatePoll` でタイマーを登録できます。

```csharp
config.Scheduler.CreatePoll(500, poll =>
{
    Console.WriteLine(poll.NowMs);
    poll.Cancel();
}, invalidateRuntime: false);
```

間隔は正の有限値をミリ秒で指定し、小数部を切り捨てて最低 1 ms とします。
`SchedulerTick` の時刻が期限に達すると登録順に呼び出します。遅れたときも一回だけ実行し、
その時刻から次の期限を決めます。`NowMs` は登録時やキー操作中も、その処理の compositor 時刻を返します。予測表示時刻より古い入力が来ても時刻は戻りません。
既定では実行後にランタイム全体を更新対象とし、`invalidateRuntime: false` で抑制できます。
`Cancel()` は複数回呼べます。reload に成功すると旧世代のタイマーは破棄され、失敗時は継続します。

### キャッシュ済み装飾の差分

通常のキャッシュ再評価では、Rust が前回と今回の検証済みツリーを比較し、
変更のある部分木を `CompositionPatch::ReplaceNode` で送ります。ツリーに変化がなければ
`managed_window_only` を返し、ツリーの再構築を省きます。強制再評価、初回評価、
置換対象の ID が対応しない場合は全体を返します。C# から Rust への転送は引き続き
ツリー全体が対象です。

### シグナルとウィンドウごとの状態

ABI v19 から `config.Signals` を利用できます。例えば `IWindowConfig` に次のメンバーを追加し、
`RenderWindow` 内で `new Label { Text = title.Value }` をツリーに含めます。

```csharp
private IReadOnlySignal<string> title = null!;

public void Configure(IConfigBuilder config)
{
    var count = config.Signals.Create(0);
    title = config.Signals.Computed(() => $"Count {count.Value}");
    config.Scheduler.CreatePoll(1000, _ => count.Update(n => n + 1),
        invalidateRuntime: false);
}
```

本描画中に `Value` を読んだウィンドウを記録し、値が変わるとその ID を compositor に通知します。
条件分岐で読まなくなったシグナルは次の本描画時に依存から外れます。追跡せずに値を得るには
`Peek()` を使います。`Computed` は初回の読み取り時に計算し、依存するシグナルが変わるまで結果を再利用します。
浮動小数点のシグナルでは上流 TS の `Object.is` と同様、`+0` と `-0` は異なる値として扱い、
`NaN` 同士の書き換えでは通知しません。
入れ子の計算でも、直近の計算で読んだシグナルの変更が再描画の対象になります。
計算内で `Peek()` した値や通常の C# フィールドの変更は再計算の契機になりません。
`var length = title.Map(text => text.Length);` は読み取りのたびに変換します。
`length.Value` は元のシグナルを追跡し、`length.Peek()` は元の値を追跡せずに変換します。
読み取り専用シグナルも `var subscription = title.Subscribe(() => Console.WriteLine(title.Peek()));`
で購読できます。解除はランタイムのコールバック内で `subscription.Dispose()` を呼びます。
同じシグナルへの同じデリゲートの登録は一つにまとめ、通知中の追加・解除は次の通知から反映します。

- `Map` は元のシグナルの通知を転送します。変換結果が同じでも通知されます。
- `Computed` と `UseComputed` の購読だけでは計算を始めません。初回の計算、依存先の変更による無効化、再計算での値の変化を通知します。無効化から次の読み取りまでは変更を一回にまとめます。通知内で値を読むと再計算の通知も同期的に届くことがあります。
  無効化後に購読を始めても、次の読み取りまでは追加の無効化通知を送りません。
- `UseEffect` 内で登録した購読は effect の終了時にも解除します。ウィンドウやレイヤーの破棄時には関連するフィールドの購読を解放します。

書き込み可能なシグナルの `Changed` には `+=` と `-=` で購読・解除できます。
同じ値の判定は `EqualityComparer<T>.Default` を使います。

描画先のないシグナルへの書き込みで全体更新が頻発する場合は、起動時に
`SHOJI_SIGNAL_UNKNOWN_DEBUG=1` を設定します。標準エラーの
`[shoji_wm/unknown-signal]` にはシグナルの番号、書き込み回数、呼び出し元が出ます。
同じシグナルと呼び出し位置の組み合わせは設定世代ごとに初回だけ表示します。
`SHOJI_SIGNAL_UNKNOWN_DEBUG_FRAMES` で表示するフレーム数を指定できます
（既定は 6、上限は 32）。診断を無効にするには `SHOJI_SIGNAL_UNKNOWN_DEBUG` を
未設定、空文字列、または `0` にします。

`Configure` で `var effect = config.Signals.Effect(() => Console.WriteLine(title.Value));`
と登録すると、登録時と依存するシグナルの変更時に同期実行されます。購読対象は毎回更新されます。
描画ごとに登録すると購読が増えるため、設定世代で一度だけ登録してください。
途中で解除するにはランタイムのコールバック内で `effect.Dispose()` を呼びます。
更新失敗時に購読状態は戻りますが、ログ出力などの外部への副作用は残ります。

`config.Signals.WindowState(window, "count", () => 0)` は同じウィンドウとキーに対し
同じシグナルを返し、Close で破棄します。設定世代全体で使うシグナルは Configure 中に作成し、
書き込みや購読変更はランタイムのコールバック内で行ってください。

TS の `createWindowState` に対応する `WindowStateKey<T>` は設定のフィールドなどに一度だけ宣言します。
同名でも別のキーは独立し、文字列版とも衝突しません。初期値には定数または
`new WindowStateKey<string>("name", window => window.Title)` のような初回だけ呼ぶ関数を渡せます。
未設定を区別する例は `new WindowStateKey<int?>("count", initial: null)` です。

```csharp
private readonly WindowStateKey<bool> minimized = new("minimized", false);

public void Configure(IConfigBuilder config)
{
    config.Events.WindowMinimizeRequest += (window, request) =>
        window.State(minimized).Value = request.Minimized;
}

public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) =>
    new ManagedWindow {
        Signals = new() { Visible = window.State(minimized).Map(value => !value) },
        Children = [new ClientWindow()],
    };
```

同じウィンドウのイベント・プレビュー・本描画で状態を共有します。close で状態を破棄し、
同じ ID が再利用されても新しいウィンドウには以前の状態を引き継ぎません。
文字列キーと型付きキーのどちらでも、close 後に古いシグナルへ書き込んだり、
`Subscribe` や `Changed +=` で購読を追加したりすると、ランタイムのコールバック内で
`ObjectDisposedException` が発生します。新しいウィンドウからシグナルを取得し直してください。

ウィンドウやレイヤーを削除すると、属性とアニメーションのシグナルへの購読も解除されます。
同じ ID の対象を作り直しても、以前のシグナルに `Subscribe` すると
`ObjectDisposedException` が発生します。`Map` を通した購読や、削除済みのシグナルを
依存先として記録した `Computed` の再購読にも同じ制約があります。

### ウィンドウ情報を購読する

`Open` で保持した `window` でも、`window.Title` や `window.IsFocused` は最新の値を返します。
描画中に読むと、その値の変更時に読み取った箇所が再評価されます。
従来どおり参照を受け取った時点の値を使うには `window.Snapshot.Title` を指定します。
`window.Signals.Title` は購読やラベルへの直接指定に使える読み取り専用シグナルです。
例えば次の設定では、タイトル変更時にラベルだけを更新します。

```csharp
public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;

public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) =>
    new WindowBorder {
        Children = [new Label(window.Signals.Title), new ClientWindow()],
    };
```

`window.Signals` はアプリ ID、位置・矩形、フォーカス、最大化、全画面、親 ID、
サイズ制約、装飾、アイコン、ホバー・押下状態なども公開します。
`Rect` は矩形単位で追跡します。位置やサイズの一部だけを使う場合は
`PositionX`、`PositionY`、`PositionWidth`、`PositionHeight` を個別に購読できます。
アイコンのバイト列や操作対象の一覧が同じ内容なら、別インスタンスでも変更通知を抑えます。

`var position = window.Position;` で位置への参照を保持できます。
固定値が必要な場合は `window.Snapshot.Position` を使います。
`position.X`、`Y`、`Width`、`Height` は読むたびに最新値を返します。
例えば描画中に `position.Width` だけを読むと、座標だけが変わっても再描画の対象になりません。
`window.Rect` は直近の初期サイズ評価または本描画で決めた `ManagedWindow.Rect` を返し、配置の指定がなければ
最新の compositor の矩形に戻ります。`RenderWindow` の中では前回の配置を読めます。
この読み取りは再描画の依存に加わりません。compositor の矩形の変更を追跡するには
`window.Signals.Rect.Value`、呼び出し時点の固定値には `window.Snapshot.Rect` を使います。

初期サイズの評価では `RenderContext.IsPreview` が `true` でも、`RenderWindow` から
ウィンドウのシグナルを購読できます。初期評価で登録した購読は本描画後も有効です。
初期サイズの評価と装飾のハンドラーは、対象ウィンドウへの操作だけをその場で返します。
他の既知のウィンドウへの操作は保留し、対象のウィンドウの評価やハンドラー、
次の本描画、通常の scheduler tick、キー操作などのイベント処理で一度だけ返します。
reload 候補のプレビューやアニメーション時刻だけを進める処理は保留分を消費しません。
複数のウィンドウへの操作をまとめて返すときは、ウィンドウを最初に登録した順に並べ、
同じウィンドウ内では保留分から発行順に返します。
送信結果のエンコードに失敗した場合は保留分を元に戻し、対象を閉じた場合は破棄します。
閉じた `WaylandWindow` に対する操作やアニメーションの予約・取消、終了時間の設定は
`ObjectDisposedException` になります。同じ ID で開き直しても古い参照は使えません。
reload 候補のプレビューと描画済みウィンドウのサイズ確認には、その時点の固定値を渡します。
ウィンドウを閉じると購読は解除され、同じ ID で開き直したウィンドウには別のシグナルを割り当てます。

### 文字列・画像・スタイルにシグナルを指定する

`new Label(title)` に `IReadOnlySignal<string>` を渡すと、描画時に文字列を読み取ります。
`new Image(path)` のパスと `FitSignal` も同様です。
例えば `Configure` で `config.Signals.Create(1f)` を保持した `opacity` があれば、
上の `title` と組み合わせて次のように使えます。

```csharp
new Label(title) {
    Style = new() { FontSize = 14, Signals = new() { Opacity = opacity } },
}
```

`Style.Signals` は `WireStyle` の全項目から自動生成され、同じ項目の固定値より優先されます。
文字列・画像パスはコンストラクターと `Text`・`Src` に同時指定できません。
`WindowRenderInputs` を使ってルートを再利用している間も値の変更を追跡します。

上流の描画処理には、reload で `Label` の文字列を空にしたとき、以前の文字が画面に残る場合があります。
[空文字の描画](ShojiWM/src/shojiwm_lib/src/backend/text.rs) はバッファを返さず、
[直前のバッファを再利用する処理](ShojiWM/src/shojiwm_lib/src/ssd/integration.rs) が働きます。
公開 API にはこのバッファだけを破棄する操作がありません。文字を消す場合は
`ReactiveChildren` で `Label` 自体を子要素から外すと、仮想画面でも消えることを確認しています。

### 装飾の再構築を一時的に抑える

上流の `suppressSSDRebuild` に対応する `config.Runtime.SuppressSsdRebuild` は
`IDisposable` を返します。単一のコールバック内では `using` を使います。
アニメーションなど複数回の呼び出しにまたがる場合はハンドルを保持し、終了時にランタイムの
コールバック内で `Dispose()` します。`dotnet/ShojiWM.NestedTests/NestedConfig.cs` に例があります。

```csharp
using var hold = config.Runtime.SuppressSsdRebuild(new() {
    WindowIds = [window.Id],
    LayerIds = [],
    OnViolation = SsdRebuildPolicy.FallbackLast,
});
```

上流の `withSSDRebuildSuppressed` に対応する `WithSsdRebuildSuppressed` は、
コールバックの戻り値を返し、例外やキャンセルでも抑制を解除します。第1引数の
`null` は既定設定です。`PointerMoveAsync` などの非同期フックでは、次のように
`Task`、`Task<T>`、`ValueTask`、`ValueTask<T>` の完了まで抑制が続きます。
通常の `async` ラムダは `Task` 版を選びます。`ValueTask` を返すメソッドは
そのまま渡せるため、フックから結果を直接返せます。

```csharp
async ValueTask RefreshAsync(PointerMoveEventSnapshot motion)
{
    await Task.Yield();
    UpdateDecoration(motion);
}

config.Events.PointerMoveAsync += motion =>
    config.Runtime.WithSsdRebuildSuppressed(
        new() { OnViolation = SsdRebuildPolicy.FallbackLast }, () => RefreshAsync(motion));
```

`WindowIds` と `LayerIds` はそれぞれ省略すると全件、空配列で対象なしです。
入れ子では最後に開始した有効なハンドルの設定を使います。`AllowManagedWindowOnly` の既定値は
`true` です。`false` なら違反の判定を行いません。配置と装飾が同じシグナルを読む場合も、
装飾を保留しながら `ManagedWindow.Signals` の配置や変形、ウィンドウ効果を更新できます。
保留中の全体評価には直前のツリーを返します。プレビューは独立して評価します。

| OnViolation | 装飾やレイヤーの変更時 |
|---|---|
| `Fallback`（既定） | 警告して通常どおり更新 |
| `FallbackLast` | 警告して保留し、解除時に対象ごとに一度だけ全体更新を要求 |
| `Warn` | 警告して抑制し、解除時の更新要求は省略 |
| `Throw` | 警告して例外を送出 |
| `SuppressUnsafe` | 警告も解除時の更新要求も省略 |

警告は同じハンドル・対象・変更種別につき一度です。描画先が登録されていない
シグナルの値を変更すると、通常は既知の全ウィンドウとレイヤーに更新を要求し、
次の scheduler tick で `runtime_dirty` を通知してポップアップのキャッシュも破棄します。
最後の描画先がなくなった場合や、`Peek()` だけで値を参照した場合も同様です。
対象 ID を指定した抑制ではこの全体更新を止めません。対象を指定しない
`FallbackLast` は解除時まで全体更新を保留します。ウィンドウやレイヤーの
スナップショットの内部同期と配置結果の記録は、未購読なら全体更新を要求しません。

ハンドルの操作と保留中の更新は
コールバックや結果のエンコードに失敗した場合に元に戻ります。

### SSD 再構築の抑制を調べる

起動時に `SHOJI_SSD_SUPPRESSION_DEBUG=1` を設定すると、標準出力に
`ssd-suppression`、イベント名、JSON が一行ずつ出ます。上流 TS と同様に
`0` も有効です。無効にするには変数を削除するか空にしてください。

- `runtime-suppress-begin` と `runtime-suppress-release` の `id` で同じハンドルを追えます。`stackDepth` は開始後または解除後の深さです。
- `runtime-suppress-delay` の `scope` と `id` は保留した変更の種類と対象です。`suppression.id` はその変更を保留したハンドルです。
- `runtime-suppress-flush-targets` は対象別の更新、`runtime-suppress-flush-runtime` は全体更新を要求します。
- `runtime-collect-dirty` は Rust 側でまとめた通知の内容です。`dirtyManagedWindowIds` と `dirtyWindowNodeIds` で配置とノードの更新を区別できます。レイヤーと全体更新は scheduler tick に載るため、ウィンドウの通知と別の行になることがあります。

同じ設定でキャッシュ評価も追跡できます。ログにはウィンドウのタイトル、
アプリ ID、位置とサイズが含まれるため、共有前に内容を確認してください。

- `runtime-preconfigure-*` は初期サイズの評価です。候補設定のプレビューと描画済みウィンドウの一時的なサイズ確認は含みません。
- `runtime-emit-*` は Open、InitialConfigure、FirstCommit の通知位置です。`runtime-evaluate-preconfigured-to-render` は初期設定から本描画への移行を示します。
- `runtime-evaluate-cached-update-snapshot` はキャッシュ評価に渡された新しいスナップショットです。
- `runtime-evaluate-existing-dirty` はツリーの再構築です。`dirtyNodeIds` は前回のルートを再利用できた場合に、値が変化したシグナルを読んでいたノードを示します。全体の再構築などで対象を絞れない場合は空配列です。
- `runtime-evaluate-existing-clean` はツリーの再利用です。`held` は抑制による再利用、`updated` は uniform の更新などでツリー ID が変わったことを示します。

診断はコールバック中に記録するため、後でロールバックされた操作もログに残ります。

### 子要素の再構築を省く

`RenderWindow` 内で、シグナルに応じて変化する部分を `ReactiveChildren` に分けられます。
例えば上の `title` とウィンドウ名を使う場合は次のように書きます。

```csharp
return new WindowBorder {
    Children = [
        new Box {
            Key = "caption",
            ReactiveChildren = new(() => [
                new Label { Text = $"{window.Title} · {title.Value}" }
            ])
        },
        new ClientWindow()
    ]
};
```

キャッシュ評価とハンドラー実行時は、同じウィンドウ・ノードパス・描画メソッドについて、
読んだシグナルと `Inputs` が同じなら前回の子要素とコールバックを再利用します。
シグナル以外の値を参照するときは、コールバックで使う値も含めて `Inputs` に渡してください。
複数なら `(window.Snapshot.Title, window.Snapshot.IsFocused)` などのタプルを使えます。比較には `Equals` を使います。
同じノードに空でない `Children` と `ReactiveChildren` を同時に指定することはできません。

通常の全評価と強制再評価では再構築し、プレビューは本描画のキャッシュを更新しません。

### 更新範囲の通知

`Label` のテキストや `Style.Signals` に渡したシグナルが変わると、そのノードのパスを
`dirty_window_node_ids` に含めます。`ReactiveChildren` は子要素を生成する親が対象です。
`ManagedWindow.Signals` だけの変更は `dirty_managed_window_ids` に含めます。
どちらも `dirty_window_ids` に対象ウィンドウを含めます。

ルートの構築や効果の評価で読んだシグナルが変わった場合、または配置と装飾が両方変わった場合は
ウィンドウ全体を更新します。前回の通知後も再評価が終わるまでは変更範囲を累積します。
この通知は再評価の範囲を決めるヒントです。実際に置換する部分木は評価後に差分から決まります。

上流の制約として、現在の [ポインター応答処理](ShojiWM/src/shojiwm_lib/src/state.rs) は
同期・非同期ともウィンドウ ID と配置の通知を使用し、ノード情報を使用しません。
同ファイルの scheduler tick 処理ではノード情報も使用します。

### ルートの再構築を省く

上の例のように、描画に使う可変の値をすべてシグナルから読むなら、設定クラスに次を追加します。

```csharp
public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;
```

キャッシュ評価とハンドラー実行時に、戻り値が前回と等しく、ルートで読んだシグナルにも
変化がなければ `RenderWindow` を省きます。子要素だけの変更は引き続き反映されます。
ツリー全体に変更がなければ C# 側の変換結果も再利用します。`EvaluateWindowEffects` は毎回実行します。

クリック・ホバー・押下のハンドラーで配置用のシグナルだけが変わり、同じ装飾ツリーを
再利用できた場合は、C ABI でツリーを再送せず、配置と変形を更新します。
ハンドラー ID とツリー ID は維持されます。描画の入力が変わってツリーを再構築した場合は
通常どおりツリーを送ります。`validate-nested` ではボタンでウィンドウを移動し、
移動先で同じボタンを押して元の位置に戻ることを確認します。

戻り値には子要素や操作ハンドラーが参照するシグナル以外の入力も含めてください。
すべてシグナルなら固定値の `true` を返せます。既定の `null` は毎回ルートを構築します。
描画時にコマンドを発行する設定では、発行も省略されるため既定のまま使ってください。
キャッシュ評価では、毎回ルートを構築する設定でも直前のツリーと比較します。
両側のツリー ID が一致すると、C ABI では変更した部分木だけを転送します。
子の数が変わった場合はその親から下をまとめて置換します。ルート自体の変更、
子の ID の並びの変更、キャッシュ ID の不一致では全体を再送します。
再構築時にシェーダーやフォント一覧を持つノードは、内部のリストが変更される可能性があるので再送します。

Rust は置換先の重複や親子の重なりを拒否し、合成後にウィンドウ領域が一つだけあることを検証します。
compositor へ渡すノード差分とシェーダーの uniform 差分は、検証済みのツリーから判定します。

## ManagedWindow による配置

ABI v20 から `RenderWindow` の最上位に `ManagedWindow` を置けます。

```csharp
return new ManagedWindow {
    Rect = new() { X = 80, Y = 40, Width = 960, Height = 640 },
    Workspace = "work", VisibleOutputs = ["DP-1"], ZIndex = 2,
    Transform = new() { Scale = .95, TranslateY = 8 },
    Opacity = .9f, Children = [new ClientWindow()],
};
```

`Workspace` は数値も指定できます。`VisibleOutputs` は未指定と空配列を区別し、重複を除きます。
`Visible = false` または `Idle = true` の間は透明度が 0 になります。
`AllowTearing` と `OpaqueRegion` の未指定時は compositor の判断に従います。
通常の装飾だけを返す設定は従来どおり unmanaged として扱います。

`ManagedWindow.Signals` では `RectX`、`RectY`、`RectWidth`、`RectHeight` を
個別に指定できます。例えば次の設定は X 座標だけをシグナルで更新します。

```csharp
return new ManagedWindow {
    Rect = new() { X = 0, Y = 40, Width = 960, Height = 640 },
    Signals = new() { RectX = left },
    Children = [new ClientWindow()],
};
```

未指定の項目は `Signals.Rect`、固定の `Rect` の順に補います。4 項目すべてを指定すると
`Signals.Rect` は読みません。一部だけを指定し、残りを補えない場合は評価エラーになります。

### ウィンドウの不透明領域

上流の `COMPOSITOR.rendering.surfacePolicy` のトップレベル向け設定は
`IWindowConfig.WindowOpaqueRegion` に対応します。`ManagedWindow` がない場合にも呼ばれます。

```csharp
public OpaqueRegionPolicy? WindowOpaqueRegion(WaylandWindow window) =>
    window.AppId == "example" && !window.Signals.IsFocused.Value
        ? OpaqueRegionPolicy.Ignore : null;
```

`Ignore` はクライアントが申告した不透明領域を無視し、`Trust` は信頼します。
`null` で compositor の既定に戻ります。`ManagedWindow.OpaqueRegion` が明示された場合は
そちらを使い、コールバックは呼びません。方針が参照したシグナルは配置と同じ範囲で追跡し、
装飾を再利用している間も評価します。ポップアップには `PopupOpaqueRegion` を使います。

### ウィンドウの重なり順

`config.CreateWindowStack()` は上流の `createWindowStack` に対応します。
次の例では、開いたウィンドウとフォーカスを得たウィンドウを最前面に出します。

```csharp
private IWindowStack stack = null!;

public void Configure(IConfigBuilder config)
{
    stack = config.CreateWindowStack(baseZIndex: 0, step: 1);
    config.Events.Open += window => stack.Add(window);
    config.Events.Focus += (window, focused) => {
        if (focused) stack.Raise(window);
    };
}

public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) =>
    new ManagedWindow {
        Signals = new() { ZIndex = stack.ZIndex(window) },
        Children = [new ClientWindow()],
    };
```

`Ids` と `Windows` は背面から前面の順で、`Back` と `Front` は空なら `null` です。
`Add(window, WindowStackPlacement.Back)` は背面に追加します。
`Raise` と `Lower` は移動したウィンドウの Z 値だけを変更します。
`MoveBefore(window, target)` と `MoveAfter(window, target)` は対象の直前・直後に移動し、
背面から `baseZIndex` と `step` で振り直します。対象が一覧にない場合は末尾に置きます。

`Has` で登録を確認でき、`ZIndexValue` は購読せず現在値を取得します。
`Remove` と `Clear` は登録とシグナルを解放します。ウィンドウの終了時にも自動で解放します。
手動で削除したウィンドウを再登録するときは `ZIndex(window)` を再取得してください。
削除前の Z 値への新規購読や、閉じたウィンドウを移動先に指定する操作は `ObjectDisposedException` になります。

### 配置だけを更新する

`ManagedWindow.Signals` で位置、ワークスペース、出力、表示・入力状態、タイル配置、
ティアリング許可、重なり順、透明度、変形にシグナルを指定できます。
`Rect` や `Transform` の一部だけを変えるときは `Computed` で値を組み立てます。
次の例では `x` と `opacity` を `Configure` で作成した `ISignal<double>` と `ISignal<float>` とします。

```csharp
// Configure
rect = config.Signals.Computed(() => new ShojiWM.Wire.ManagedWindowRectSnapshot {
    X = x.Value, Y = 40, Width = 960, Height = 640,
});

// RenderWindow
return new ManagedWindow {
    Signals = new() { Rect = rect, Opacity = opacity },
    Children = [new ClientWindow()],
};
```

`rect` は設定クラスの `IReadOnlySignal<ShojiWM.Wire.ManagedWindowRectSnapshot>` フィールドです。
`WindowRenderInputs` でルートを再利用すると、配置だけが変わったキャッシュ評価では
装飾ツリーの再構築と転送を省けます。`Signals.VisibleOutputs` の値が `null` のときは
固定値にかかわらず全出力が対象です。空配列はどの出力にも表示しません。

### ウィンドウごとの変形

`WaylandWindow.Transform` は通常の装飾と `ManagedWindow` の両方で使えます。
次の例では、開いたウィンドウを中心から拡大しながら徐々に表示します。

```csharp
private readonly AnimationVariable open = new("open");

public void Configure(IConfigBuilder config)
{
    config.Events.Open += window => {
        var t = window.Animation.Signal(open);
        var scale = config.Signals.Computed(() => .85 + .15 * t.Value);
        window.Transform = new() {
            Signals = new() { ScaleX = scale, ScaleY = scale, Opacity = t },
        };
        window.Animation.Start(open, new() { Duration = 180, Easing = AnimationEasing.EaseOut });
    };
}
```

`Origin`、`TranslateX`、`TranslateY`、`ScaleX`、`ScaleY`、`Opacity` に固定値を設定でき、
`Signals` の同名の値を優先します。原点の既定値は中央の (0.5, 0.5) です。
イベントから `window.Transform = window.Transform with { TranslateX = 12 };` のように変更できます。

`ManagedWindow` で明示した項目はウィンドウ側の値より優先されます。
`ManagedWindow.Transform.Signals` で変形の各項目を個別にバインドできます。
同じ項目に固定値とシグナルがある場合はシグナルを優先し、
拡大率は軸ごとの指定、両軸共通の `Scale`、ウィンドウ側の値の順に解決します。
たとえば次の設定は右端を固定し、水平方向だけを伸縮します。

```csharp
new ManagedWindow {
    Transform = new() {
        Origin = new() { X = 1, Y = .5 },
        Signals = new() { ScaleX = scale },
    },
    Children = [new ClientWindow()],
}
```

`window.Transform.Signals` と `ManagedWindow.Transform.Signals` はどちらも `OriginX` と
`OriginY` を受け取ります。軸ごとのシグナルは同じ側の `Origin` より優先されます。
`ManagedWindow` で原点の片軸だけを指定すると、もう一方はウィンドウ側の値を引き継ぎます。
`Visible = false` または `Idle = true` のとき透明度は 0 です。
シグナルによる変形だけが変わる場合は配置の変更として通知します。

## 数値のアニメーション

`AnimationVariable` はインスタンスが識別子です。設定のフィールドに保持し、
開始時と描画時に同じ変数を渡します。値はウィンドウやレイヤーごとに独立しています。

```csharp
private readonly AnimationVariable fade = new("fade");

public void Configure(IConfigBuilder config)
{
    config.Events.Open += window => window.Animation.Start(fade, new() {
        Duration = 180, From = 0, To = 1, Easing = AnimationEasing.EaseOut,
    });
    config.Events.CreateLayer += layer => config.Layer.Animation(layer).Start(fade, new() {
        Duration = 500, Repeat = AnimationRepeatMode.PingPong,
    });
}

public CompositionNode RenderWindow(WaylandWindow window, RenderContext context) =>
    new WindowBorder {
        Style = new() { Opacity = (float)window.Animation.Signal(fade).Value },
        Children = [new ClientWindow()],
    };
```

`Duration` はミリ秒で、小数点以下を切り捨て、最短 1 ms とします。
`From` を省くと現在値（初期値 0）から、`To` を省くと 1 まで補間します。
`Repeat` は省略で 1 回、`Loop` で繰り返し、`PingPong` で往復します。
`Running` で実行中かを確認し、`Stop` で現在値を保持、`Set` で停止して値を指定できます。
各フレームでは開始順に処理します。実行中の再指定では順番を維持し、停止・完了後の再開では末尾に回ります。
フレーム途中で未処理の変数を再指定すると、そのフレームから新しい設定を使います。新規の変数は次のフレームから進みます。
`From` の変更通知は新しいアニメーションの登録前、終了値の通知は停止前に届きます。
終了値の通知内で同じ変数を再開始しても、上流と同じく通知後に停止します。
`Signal` は同じ変数に対して同じ派生シグナルを返します。購読だけでは初回の読み取りまで通知しません。
読み取り後は次の変更時に無効化を通知し、その後の変更を次の読み取りまでまとめます。再計算で値が変わるともう一度通知します。
レイヤーの効果には `config.Layer` を保持して `Animation(layer).Signal(fade).Value` を読みます。
数値と `ScheduleAnimation` の両方で `AnimationEasing` の `Linear`、`Ease`、`EaseIn`、
`EaseOut`、`EaseInOut`、`EaseOutCubic`、`EaseInOutCubic`、`EaseOutExpo`、
`CubicBezier(x1, y1, x2, y2)` が使えます。数値には `Easing = t => t * t` のような関数も渡せます。
同じ compositor 時刻での補間は 1 回です。対象の破棄で補間と購読が解除されます。

初期サイズの評価中に `Open` などで開始し、本描画の時点でも実行中の数値アニメーションは、
初回の本描画を起点に `From` から再開します。`FirstCommit` では開始値を読み取れます。
停止済み・完了済みのものや別のウィンドウ、レイヤーのアニメーションは影響を受けません。
初期サイズの評価で読んだシグナルの依存関係は本描画で置き換わります。reload 候補の
プレビューや描画済みウィンドウのサイズ確認では、本描画の依存関係を置き換えません。

## ウィンドウのアニメーション

ABI v21 から `WaylandWindow.ScheduleAnimation` で compositor に補間を依頼できます。
終了時は `SetCloseAnimationDuration` でウィンドウを保持する時間も設定します。

```csharp
config.Events.StartClose += window => {
    window.SetCloseAnimationDuration(150);
    window.CancelAnimation("open");
    window.ScheduleAnimation(new() {
        Channel = "close",
        Offset = new() { To = new() { X = 0, Y = 12 }, Duration = 150 },
        Opacity = new() {
            From = 1, To = 0, Duration = 150,
            Easing = AnimationEasing.CubicBezier(.2, 0, .8, 1),
        },
    });
};
```

`Duration` はミリ秒単位で小数部を切り捨て、最小値は 1 です。
既定のチャンネルは `"default"`、補間は線形です。`Rect` は上書き、`Offset` は加算、
`Opacity` は乗算が既定です。乗算を指定できるのは `Opacity` だけです。
`CancelAnimation()` はチャンネルを指定せずに取消を送ります。

同じ予約設定を何度も使う場合、`RectSignal`、`OffsetSignal`、`OpacitySignal` に
各トラックのシグナルを指定できます。`ScheduleAnimation` を呼ぶたびに各シグナルを
一度だけ読み取ります。シグナルがあれば固定のトラックより優先し、値が `null` なら
そのトラックを省きます。複数の値を組み合わせる場合は `config.Signals.Computed` を使えます。

```csharp
var distance = config.Signals.Create(120d);
var entry = new WindowAnimation {
    Channel = "entry",
    OffsetSignal = distance.Map(x => new OffsetAnimation {
        From = new() { X = x, Y = 0 },
        To = new() { X = 0, Y = 0 },
        Duration = 250,
    }),
};
config.Events.Open += window => window.ScheduleAnimation(entry);
```

`distance.Value` の変更は次の予約から反映されます。同じウィンドウの同じチャンネルで
進行中のトラックを再予約すると、上流の compositor が補間中の値を開始値に使います。

## ShaderEffect による装飾

ABI v22 から `ShaderEffect` で子要素の領域に描画効果を指定できます。
次の例は背景をぼかしてノイズを加えます。

```csharp
var title = new ShaderEffect {
    Shader = new() {
        Input = EffectInput.Backdrop(),
        Pipeline = [EffectStage.DualKawaseBlur(8, 3), EffectStage.Noise(.02f)],
    },
    Children = [new Label { Text = window.Title }],
};
```

`EffectInput.FromShader` と `EffectStage.FromShader` は `ShaderModule` を受け取ります。
`Path` は compositor が読み取れるシェーダーのパスです。
`ShaderUniform.Value("tint", 1, .5f, 0, 1)` は vec4、
`ShaderUniform.Array("points", 2, 1, 2, 3, 4)` は vec2 の配列です。
シグナルも指定できます。例えば `level` が `ISignal<float>` のときは次のように書きます。

```csharp
var shader = new ShaderModule {
    Path = "tint.glsl",
    Uniforms = [
        ShaderUniform.Value("level", level),
        ShaderUniform.Vector("tint", 4, level.Map(x => new[] { x, .5f, 0f, 1f })),
        ShaderUniform.Array("points", 2, level.Map(x => new[] { x, 0f, 1f, x })),
    ],
};
```

ベクトルの成分や配列の一部だけを変える場合は、固定値と `ShaderUniformScalar` を組み合わせます。

```csharp
var phase = new ShaderUniformScalar(level);
var tint = ShaderUniform.Vector("tint", 1, phase, 0, 1);
var weights = ShaderUniform.ComponentArray("weights", 1, 1, phase, .25f);
var points = ShaderUniform.ComponentArray("points", 2, 0, 0, phase, 1);
```

`ComponentArray` の第 2 引数は 1 要素の幅です。上の `points` は vec2 で
`(0, 0)` と `(phase, 1)` の 2 要素になります。成分の並びは登録時にコピーします。
配列長や参照するシグナルも変更する場合は `ISignal<ShaderUniformScalar[]>` を
第 3 引数に渡し、配列ごと差し替えます。

ベクトルと配列は幅 1～4 の要素を平坦な `float` 列で渡します。評価時に値をコピーし、
空の列、幅が合わない列、非有限値は拒否します。配列を変更するときは新しい配列をシグナルに代入します。
`CompiledEffect` では取り込み余白と更新条件にもシグナルを指定できます。
例えば `padding` が `ISignal<int>`、`dirty` が `ISignal<bool>` の場合は次のように書けます。

```csharp
var blur = new CompiledEffect {
    Input = EffectInput.Backdrop(),
    CapturePaddingSignal = padding,
    Refresh = EffectRefresh.Manual,
    DirtyWhenSignal = dirty,
    ManualBase = EffectRefresh.Damage,
    DamagePaddingSignal = padding.Map(n => n + 2),
    Pipeline = [EffectStage.DualKawaseBlur(4)],
};
```

評価時にはシグナルを固定値より優先します。`DirtyWhenSignal` は手動更新のときだけ、
`DamagePaddingSignal` は `Refresh` または手動更新の `ManualBase` が `Damage` のときだけ読み取ります。
装飾ではこれらの値や取り込み余白が変わるとシェーダーのノードを置換します。
ポップアップと背景効果はそれぞれの評価時点の値を使います。

テクスチャは `ShaderTexture` で名前と入力を指定します。
`RenderTo` の第 3 引数に依存元を指定すると、その入力が変化したときだけ
`StateTexture` を更新します。効果の構成は上流の変換処理で検証されます。
`validate-nested` は Mesa のソフトウェア描画で入力シェーダーをコンパイルし、
uniform の変更と reload 後の初期化を画面のピクセルで検証します。実機 GPU は対象外です。

`WindowRenderInputs` で装飾ツリーを再利用する場合、入力シェーダーと最上位ステージの
シグナルに連動した uniform は個別に依存を追跡します。変更された値を読み直し、
数値が同じならツリー ID を維持します。`SuppressSsdRebuild` で装飾を保留している間も
これらの uniform を更新します。テクスチャ入力や入れ子の効果は通常のノード依存になります。

キャッシュ評価で入力シェーダーや最上位ステージの uniform 値だけが変わると、
Rust 側は `CompositionPatch::ShaderUniform` 相当の差分を compositor に渡します。
型や配列長の変更、入れ子の効果の変更ではノードを置換します。
C# から Rust へは、該当するシェーダーを含む部分木を送ります。
ルートがシェーダーの場合は全体を送ります。

`EvaluateWindowEffects` の結果は毎回 C ABI で渡します。Rust は各スロットの領域、
余白、効果の構成、uniform の型と配列長を比較します。入力シェーダーや最上位ステージの
uniform 値だけに変更があれば、キャッシュ評価の `window_effect_uniform_only` を有効にします。
装飾ツリーが変わらない場合の `managed_window_only` も維持します。

## 背景とウィンドウ本体の効果

ABI v23 から `IWindowConfig` に次のメンバーを実装できます。

```csharp
public CompiledEffect? BackgroundEffect => new() {
    Pipeline = [EffectStage.Noise(.03f)],
};

public WindowEffects? EvaluateWindowEffects(WaylandWindow window) =>
    window.IsFocused ? new() {
        Behind = new() {
            Effect = new() { Pipeline = [EffectStage.DualKawaseBlur()] },
            Outsets = 8,
        },
    } : null;
```

背景は enable 時と reload 候補の検証時に読み取り、候補を破棄した場合は以前の設定を保持します。
ウィンドウ本体には `Behind`、`BehindRootSurface`、`InFront`、`Replace`、
`BehindSubsurfaces`、`ReplaceSubsurfaces` を指定できます。
各効果の `Outsets` は一括または上下左右で指定できます。
ウィンドウごとの評価では `RenderWindow` と同じ範囲でシグナルの依存を追跡します。

## レイヤーとポップアップの描画効果

ABI v24 から `IWindowConfig` に次のメンバーを追加できます。
対象出力に属するサーフェスごとに評価します。効果を解除するときは `null` を返します。

```csharp
public WindowEffects? EvaluateLayerEffects(ShojiWM.Wire.WaylandLayerSnapshot layer) =>
    layer.Namespace == "panel" ? new() {
        Behind = new() {
            Region = "input",
            Effect = new() { Pipeline = [EffectStage.DualKawaseBlur()] },
        },
    } : null;

public WindowEffects? EvaluatePopupEffects(ShojiWM.Wire.WaylandPopupSnapshot popup) =>
    new() {
        Replace = new() {
            Effect = new() { Input = EffectInput.Popup(), Pipeline = [EffectStage.Noise(.02f)] },
        },
    };

public OpaqueRegionPolicy? PopupOpaqueRegion(ShojiWM.Wire.WaylandPopupSnapshot popup) =>
    popup.ParentKind == ShojiWM.Wire.PopupParentKindSnapshot.Layer ? OpaqueRegionPolicy.Ignore : null;
```

レイヤーの `Behind` で背景を入力にしたときだけ、`Region` に `"input"` または
`"blur-region"` を指定できます。入力とスロットの組み合わせは上流の公開 API で検証します。

[上流 TS](ShojiWM/tools/decoration-runtime.ts) と同様に、ポップアップの効果と
不透明領域の方針はシグナルを購読しません。ポップアップの構成変更、全体更新、
reload で再評価されるときに最新の値を読みます。レイヤーと共有するシグナルを
変更してレイヤーだけが更新された場合、ポップアップは前回の描画効果を維持します。

上流の [winit](ShojiWM/src/shojiwm_lib/src/backend/winit.rs) には置換描画の制約があります。
上の例のような `Replace` は API の検証を通りますが、描画時に
[効果の実行処理](ShojiWM/src/shojiwm_lib/src/backend/shader_effect.rs) に
`layerSource` と `popupSource` が渡りません。仮想画面ではレイヤーの入力が利用できないという
警告が出て、両面の置換色を確認できませんでした。外側の公開 API からは修正できません。
透明な面の背景に描く場合は `Behind` と `EffectInput.Backdrop()` を使えます。

## レイヤー一覧と作業領域

`Configure` で `config.Events.CreateLayer`、`UpdateLayer`、`DestroyLayer` を購読できます。
通知にはその時点のスナップショットを渡します。更新通知は出力、アンカー、占有領域または
占有する辺が変わった場合に発生します。位置だけの変化も一覧には反映します。

`config.Layer.Current` は全出力の ID 別一覧です。`List` で ID 一覧、
`ForOutput(name)` で指定出力のレイヤーを取得できます。
`ReservedInsets(name)` は各辺の予約量、`UsableArea(name)` は出力位置と倍率を考慮した
作業領域を返します。解像度が取得できない場合は `null` です。
どちらも第 2 引数に `layer => layer.Namespace != "overlay"` などの条件を指定できます。

`config.Layer.Signals(layer)` でレイヤーごとの読み取り専用シグナルを取得できます。
`PositionX`、`PositionY`、`PositionWidth`、`PositionHeight` は個別に購読できます。
レイヤーでも `config.Layer.Signals(layer).Position` を保持して、座標とサイズを個別に追跡できます。
次の例は `UpdateLayer` が発生しない位置だけの変更も検出します。

```csharp
config.Events.CreateLayer += layer => {
    var panel = config.Layer.Signals(layer);
    config.Signals.Effect(() => Console.WriteLine($"{panel.Id.Value} y={panel.PositionY.Value}"));
};
```

`Namespace`、`Layer`、`OutputName`、`Anchor`、`ExclusiveZone`、`ExclusiveEdge`、
`Margin`、`KeyboardInteractivity`、`DesiredSize` も最新の値を返します。
`DestroyLayer` 内では破棄直前の値を参照できます。同じ ID で再作成した場合は新しいシグナルになります。

ABI v25 から `EvaluateLayerEffects` で読み取ったシグナルをレイヤー単位で追跡します。
値が変わると、次の `SchedulerTick` で対象のレイヤー ID を通知します。
上流の compositor はこの通知でレイヤー効果のキャッシュを更新します。
レイヤーの破棄時には依存と未送信の通知を削除します。
ポップアップの効果は上流と同様に、評価時の値を読み取り、購読は行いません。

## アプリアイコンと画像

`new AppIcon { Style = new() { Width = 16, Height = 16 } }` で現在のウィンドウのアイコンを表示します。
`window.Icon` から通知されたアイコン名とバイト列を参照できます。

上流 API の制約として、`DecorationNodeKind::AppIcon` は画像データを保持せず、
compositor はウィンドウのアイコンとアプリ ID を使います。個別ノードでのアイコン差し替えには対応していません。
`Image.Src`、`ShaderModule.Path`、`EffectInput.Image` の相対パスは、元の設定プロジェクト
（.csproj）または直接指定した DLL のディレクトリを基準に解決します。絶対パスはそのまま使えます。
従来、起動ディレクトリを前提にしていた相対パスは設定側に合わせて変更してください。

画像ファイルを指定する場合は `new Image { Src = "logo.png", Fit = ImageFit.Cover }` を使います。
`Fit` は `Contain`（既定）、`Cover`、`Fill` のいずれかです。

## 文字の太さ

ABI v26 から `Style.FontWeight` に `"normal"`、`"medium"`、`"semibold"`、`"bold"`、
または `550` などの整数を指定できます。既定値を使う場合は省略します。
上流の描画処理が使う符号なし 16 ビットの範囲に合わせ、0〜65535 の整数を受け付けます。
ABI では数値と名前を区別し、Rust 側で上流の `WireStyle` 用の値に変換します。

## 装飾のキーと操作イベント

`CompositionNode.Key` に兄弟間で一意な文字列を指定すると、子要素の並べ替え後も
同じ要素のハンドラー ID を使えます。キーがない子要素は種類と位置で区別します。
上流に合わせてノード ID は `root.Button#close` や `root.Label[0]` の形式になります。
`Fragment` で複数の子要素をまとめられます。

```csharp
new Button {
    Key = "close", OnClick = window.Close,
    OnHoverChange = hovered => hover.Value = hovered,
    OnActiveChange = pressed => active.Value = pressed,
}
```

`hover` と `active` はウィンドウごとに用意した `ISignal<bool>` です。
ポインターが離れたときとボタンを離したときには、それぞれ `false` が渡されます。
要素を削除すると、そのハンドラー ID は無効になります。

### 関数コンポーネント

`RenderWindow` が返す装飾ツリーに `new Component(hooks => ...)` を置く。返すのは装飾ノードで、配置用の `ManagedWindow` は外側に置く。使用例は `dotnet/ShojiWM.NestedTests/NestedConfig.cs` の Marker。ウィンドウ、親パス、描画メソッド、兄弟内の位置または `Key` ごとに状態を保持する。並べ替える兄弟には固定キーを付ける。

- 描画ごとに同じ順番で `UseState`（初期値または初期化関数）、`UseComputed`（派生シグナル）、`UseMemo`（計算結果の再利用）、`UseRef`（通知しない可変参照）を呼ぶ。依存引数を省いたメモは初回だけ計算する。
- `UseMemo`、`UseLayoutEffect`、`UseEffect` は依存引数を順に比較する。文字列と同じ型の値型は値で比較し、浮動小数点の正負のゼロを区別する。文字列以外の参照型は同じインスタンスの場合だけ一致する。例えば同じ内容の `record class` を毎回作ると、そのたびに再実行される。
- 初期サイズの評価から本描画まで同じコンポーネントの状態を保持する。reload 候補のプレビューと描画済みウィンドウのサイズ確認では一時的な状態を使う。削除や close でシグナルを解放する。通常の C# オブジェクトと同様、ref の内容を直接変更した場合は描画失敗時も変更が残る。
- `UseLayoutEffect` → `UseEffect` の順に描画後に実行し、依存引数の変更時は前回返した `Action` を呼んでから再実行する。依存引数を省くと初回だけ実行する。`OnCleanup` は上流の実装に合わせ、再描画で登録を置き換えるときにも前回分を呼ぶ。初期サイズの評価でも実行し、本描画で依存引数が変わらなければ再実行しない。ツリー全体のキャッシュ再利用時、reload 候補のプレビュー、描画済みウィンドウのサイズ確認では実行しない。
- 同じウィンドウで複数のコンポーネントをまとめて削除するときは、最初に登録した順に後始末を行う。キー付き要素の並べ替えでは順序を維持し、一度削除して追加し直した要素は末尾に回る。
- 削除・close・reload・shutdown 時に後始末を行う。描画や ABI 結果の構築に失敗した場合は、新しい effect を停止し、停止済みの旧 effect を再実行する。外部 I/O や実行済みの `OnCleanup` 自体は取り消せない。再開が必要な購読は `UseEffect` で登録し、解除処理を返す。

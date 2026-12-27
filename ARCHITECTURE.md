# DownKyi Architecture

本文件只保存 current owner、依賴方向、不能從程式碼直接推導的 invariant，以及對應的可執行防線。具體類別清單、呼叫順序與數量以 current code 和 audit 結果為準；若兩者不一致，在同一 PR 修正本文件。

## 閱讀入口

1. 從 `src/DownKyi.Desktop/Composition/DesktopComposition.cs` 找產品組裝。
2. 跟進受影響模組的 local composition、contract、constructor 與 focused tests。
3. 需要正式命令時只讀 `docs/operations/verification-and-rollback.md`。
4. 目前工作只從 [DownKyiCore 工作項目](https://github.com/users/crazysmile-PhD/projects/2) 選取；單一工作的背景、scope、evidence 與驗收看其 linked Issue，完成歷史看 Project、Git、PR 與 `CHANGELOG.md`。

領域路由見 `docs/maintenance.md`；仍有效的設計理由見 `docs/design-docs/README.md`。

## 目錄與命名

產品專案統一位於 `src/`；`tests/`、`benchmarks/`、`tools/`、`script/` 與
`docs/` 分別保存測試、效能實驗、開發工具、建置／維護腳本與文件。
根目錄保存 solution、共用建置設定與專案入口文件。搬移原始碼不改變 assembly
名稱、使用者資料位置或發布包內的路徑；historical rebuild 仍以舊 checkout 的
目錄結構為準。

ViewModel 採用 `<概念>ViewModel`，例如 `LoginViewModel`，檔名與型別同名；
不再疊加 `View` 前綴。Partial 檔案保留相同主名並以職責作後綴，例如
`NetworkViewModel.State.cs`。View 與 ViewModel 的關係由既有 Avalonia
DataTemplate 和 typed factory 明確指定，不另加依名稱猜測型別的 locator。
保留能區分領域、協定與 UI projection 的名稱，不能只為縮短檔名而製造歧義。
對話框 View 位於 `Views/Dialogs`，以 `<概念>Dialog` 命名，例如
`AlertDialog`、`DownloadSetterDialog`；不再疊加 `View` 前綴。

下載模組位於 `src/DownKyi.Desktop/Services/Download`：`Planning` 保存準備、
選擇與 admission，`Transfer` 保存 HTTP 傳輸、續傳與換來源，`Artifacts` 保存
產物轉換、輸出路徑與檔案發布，`Presentation` 保存 UI 投影與對話框適配，
`Runtime` 保存排程、pipeline 與啟停。模組根目錄保留 composition 與 runtime
factory，供維護者從組裝入口跟進對應責任。這些目錄沿用既有 namespace、
型別與 assembly；狀態、取消、重試與實體檔案的 owner 仍由下述 invariant 約束。

## Current owner map

```mermaid
flowchart TD
    Entry["DownKyi\nminimal executable"] --> Desktop["DownKyi.Desktop\nAvalonia + composition + desktop runtime"]
    Desktop --> Core["DownKyi.Core\nBilibili protocol + content conversion"]
    Desktop --> Application["DownKyi.Application\nuse cases + ports"]
    Desktop --> Domain["DownKyi.Domain\nstate rules"]
    Desktop --> Infrastructure["DownKyi.Infrastructure\nmedia runtime + durable adapters"]
    Infrastructure --> Application
    Infrastructure --> Domain
    Core --> Application
    Application --> Domain
```

- `DownKyi` 只含最小 `Program` bootstrap，只引用 Desktop；不得擁有 UI、套件、資源或生命週期。
- `DownKyi.Desktop` 擁有 Avalonia App、Views、ViewModels、UI projections、desktop adapters、Host composition、導航／對話框與下載 runtime。`DesktopThemeController` 是唯一 theme switch owner；semantic tokens 由 `DesignTokens.axaml` 擁有。
- `DownKyi.Application` 擁有 use cases，以及 Bilibili HTTP、cookie／buvid、logging、physical output path、媒體處理與設定 snapshot 等 contracts。
- `DownKyi.Domain` 的 `DownloadTask` 是 durable state transition 的權威。
- `DownKyi.Infrastructure` 擁有 FFmpeg runtime、資料目錄選擇／舊資料搬移／維護、設定與登入檔持久化、legacy SQLite adapter、SQLite download store、登入 Cookie adapter 與瀏覽器 header 解析、async Bilibili transport、single-flight buvid、physical path resolver 與 private logging sink／retention／exporter。資料位置、設定 JSON 與 SQLite 相容契約保持不變；登入憑據另依安全儲存遷移契約升級。
- `DownKyi.Core` 必須保持 headless，擁有 Bilibili DTO／protocol 與內容轉換；不再擁有 FFmpeg runtime、設定持久化或資料目錄相容實作。Core 與 Infrastructure 各自依賴 Application，不得互相 reference。UserSpace 協定由 caller 傳入是否存在已儲存登入資料，不能直接探查本機檔案。彈幕轉換只產生 ASS 文字與 XML 文件，不開啟實體輸出檔案；寫入由 Desktop 既有的產物寫入流程負責。

Prism、DryIoc、EventAggregator、RegionManager、ContainerLocator、第二個 router／container 或 service locator 都不得重新引入。否則會產生平行生命週期、導航狀態或依賴解析 owner。

## Composition 與外部協定

Navigation／Dialog 的 enum-to-type mapping 分別只由既有 typed factory 擁有；
`DesktopInteractionComposition` 枚舉 typed identities，從 factory 取得型別並註冊為
transient，不再手寫第二份 DI 型別清單。頁面的 ViewModel-to-View mapping 仍由
`App.axaml` DataTemplates 擁有。Real Host smoke 枚舉全部 route 與 dialog，驗證
解析、transient instance isolation，以及每個 route 恰有一個可建立的 production
template；不以字串命名慣例、assembly scanning 或第二個 registry 推測對應關係。

Desktop composition root 只選擇模組；Navigation／Dialog／Download 的實作、生命週期和多介面 alias 由各自 local composition 接合。`DownKyiHost` 預設仍驗證必要依賴與 lifetime；Release 產品啟動只解析當下路徑所需服務，完整 composition 由測試驗證。主視窗先顯示不含功能狀態的最小 shell，第一幀後才解析 `MainWindowViewModel` 並導向首頁；這只縮短 first-visible path，不改變 navigation、diagnostic 或 readiness 的 owner。這些驗證仍不能取代產品組裝與行為測試。

Bilibili endpoint adapters 留在 `src/DownKyi.Core/BiliApi` 以維持 DTO 與協定相容。所有 production 呼叫必須使用注入的 async port：普通 API 經 `IBilibiliApiClient`；QR 登入由同一個隔離 `IBilibiliLoginSession` 貫穿 generate、poll 與 trusted callback，以保留 response cookies。Host 是 client、session factory、cookie、buvid 與 network settings 的唯一組合點；不得恢復 static client、global `Configure()` 或同步 HTTP compatibility path。

Bilibili transport 是每次嘗試的重試與逾時 owner；deadline 涵蓋取得標頭及完整文字／二進位回應，網路 stream 不交付 caller。Core 只解析已讀完的 protobuf；檔案回應仍以固定大小 buffer 串流寫入，成功後由既有 client 發布暫存檔。本地開檔／寫入／flush／釋放失敗保留原例外並越過網路重試；來源讀取失敗沿用同一 attempt 預算。逾時必須回傳可記錄的 typed failure，只有 caller token 取消才保留取消語意。帳號資訊刷新不應影響首頁登入入口的可用性。

GitHub release 的 HTTP、JSON contract 與解析由 Infrastructure 擁有；Desktop composition 提供 repository identity 與 HttpClient 設定，Desktop 決定何時檢查及顯示更新提示。版本比較與 skip-version 等價性共用 Application 的 `SemanticVersionPolicy`；HTTP service 不保存目前應用版本。

`SettingsManager` 在同一 owner 內發布已驗證的 immutable snapshot，`SettingsStore` 直接讀取它；普通同值更新不序列化、不替換快照或發布變更，集合以內容判斷。舊 JSON model 保留為持久化與 legacy accessor 的相容適配，legacy setter 在同一鎖內同步並校驗快照。去抖寫入與 durable commit 沿用既有 write gate／版本檢查；commit 即使值相同仍履行落盤契約，只有原子取代成功後才能發布候選快照。

下載地址的 HTTP 探測、HTTPS redirect 與 Cookie header 決策由 Infrastructure 的 `DownloadAddressResolver` 擁有；每次跳轉重新產生 header，攜帶登入資料時不得跨 origin。Desktop download runtime 消費解析結果，保留 Range 傳輸與調度責任。

FFmpeg 處理命令由共用 base arguments 停用無即時消費者的定期 stats；ffprobe 的 JSON 輸出及進程診斷仍完整交給既有解析與錯誤分類。工具箱的 `ToolboxOutputBuffer` 只保存每次操作最近 64 Ki 字符的畫面預覽，合併待套用的 UI 更新並排除上一操作的 callback；它不擁有媒體作業、進程結果或背景工作的取消。

新登入先只在記憶體中驗證候選 Cookie，驗證成功才寫入安全儲存；驗證失敗或提交前取消會恢復原快取，不能破壞暫時無法解密的舊憑據。登入憑據由注入的 `LoginHelper` 統一持有記憶體快取與安全持久化狀態。系統儲存使用 Microsoft 的跨平台 storage adapter（Windows CurrentUser DPAPI、macOS Keychain、Linux libsecret）；不得啟用其明文 fallback。非機密 metadata 的 profile identity 隨資料目錄搬移，不包含版本或安裝路徑。寫入先持久化 新憑據的隨機識別碼與 ownership，再寫入／讀回驗證，最後原子切換 active credential reference；只有切換完成才移除舊憑據。未提交與退休憑據 的清理在重新開啟時重試。一般目錄搬移不得複製舊明文 Cookie；其來源由憑據 owner 讀取並在提交後清理。登出保留禁用 legacy import 的 metadata，避免殘留副本復活登入。憑據缺失、無法解密或系統服務不可用均不得刪除設定、下載資料庫或續傳檔。

## Navigation 與 UserSpace invariant

- ViewModel／caller 只依賴 Application 的 `IAppNavigationService` 與 `IAppDialogService`。只有 local composition 的 factories 可依 typed enum 選擇已註冊的 transient View／ViewModel；adapter 不得持有 container。
- `DialogContentFactory` 以 DI 建構獨立的對話框 ViewModel，由窗口的關閉鏈等待取消與 async disposal；根容器不持有這些已關閉的模型。下載設定先開窗，再由對話框按字幕選項載入軌道；未嘗試、無資源與查詢失敗保持不同結果，預覽 URL 不作為持久化下載來源。
- Main-region back 必須先縮減既有 history 並恢復原 View／ViewModel instance；只有沒有 history 時才建立 typed parent route。違反會遺失頁面、查詢與選取狀態。
- UserSpace 公開收藏由單一 coordinator 映射成 snapshot；返回相同 MID 時保留原頁面與清單。失效收藏仍可辨識，但不可選取、開啟或加入下載。
- 使用者空間先顯示 profile，再載入概要；合集與收藏夾保留固定入口，僅在開啟標籤時讀取所需分頁。父頁以 identity、頁碼與頁面 lifetime 導航，子頁的讀取連結該 lifetime；離開父頁會取消在途讀取。`IUserSpacePageLifetime` 只提供目前的頁面 identity／位置與恢復入口，不建立資料快取。返回時復用仍屬於同一 MID／route 的已載入子頁，只補載被取消的未完成頁；巢狀導航已替換 region 時按保存的標籤與頁碼重建，不能顯示另一個使用者的資料。空資料與載入失敗分別顯示，失敗需由重試或重新選頁觸發請求。
- 裸 `/list/<MID>` 使用 `PublicationNavigationPayload` 表示全部投稿；帶正整數 `sid` 的 URL 使用獨立 `SeriesNavigationPayload` 載入指定系列。無效 `sid`、API failure 或 MID／series identity 不匹配都 fail closed，不得退回全部投稿。
- 投稿分頁以 WBI `page.count` 為準；收藏的 `media_count` 不是 filtered count，只能依 `has_more` 擴展。返回時保留 query、頁碼與既有 media instances；只有被取消的未完成頁補載。
- 可變 `PathIconData` geometry 必須由 factory 為各 ViewModel 建立獨立 instance，避免主題更新污染其他頁面。
- Toolbox 父頁以可見期 token 約束 BiliHelper 的手動反查；父頁離開、子標籤替換與釋放都會結束 lookup，遲到成功或失敗不得修改頁面。排隊中的初始子頁導航也必須核對原可見期。此 token 不控制轉碼、提取或下載等媒體工作的背景生命週期。
- Delogo 的單幀預覽由頁面以獨立 token 繼承父頁可見期，選檔與抽幀共用該次預覽的取消；正式去水印及提取不繼承此 token。只有預覽就緒才一起發布匹配的路徑與原尺寸位圖，失敗／取消保留上份完整選擇。頁面擁有返回流及自建位圖的釋放，繪圖控制項只借用位圖；隱藏頁面不必重建已完成的預覽。

## Download invariant

```mermaid
flowchart LR
    Select["typed content selection"] --> Prepare["DownloadPreparationService"]
    Prepare --> Plan["DownloadActionPlanner"]
    Plan --> Add["AddToDownloadService"]
    Add --> Duplicate["durable duplicate policy"]
    Duplicate --> Admission["DownloadTaskAdmissionService"]
    Admission --> App["Application commands"]
    App --> Domain["Domain DownloadTask"]
    App --> Store["SQLite store"]
    Store --> Dispatch["post-commit dispatcher"]
    Dispatch --> Queue["Queue DownloadTaskId"]
    Queue --> Runtime["orchestrator + pipeline"]
    Runtime --> Backend["built-in transfer backend"]
    Runtime --> Media["artifacts + FFmpeg + validation"]
    Runtime --> App
    App --> Projection["Desktop projection"]
```

命名模板只在建立新草稿時由既有 planning owner 展開，直接使用當次 video／section／page；設定 UI 共用的分隔符資料仍由 Core 提供。既有任務及歷史的路徑與 ID 是已持久化資料，恢復／續傳不得依目前命名設定重新計算。

### Durable state

- SQLite adapter 將前景或具有 synchronization context 的呼叫排入背景；已在沒有 synchronization context 的 thread-pool 上則直接執行同步資料庫工作。Application 的單一 mutation gate 序列化 aggregate 讀取、transition、持久化與 committed snapshot 發布，不為每個歷史 task 保存 lock。讀取查詢仍獨立執行；既有 optimistic version 與 transaction 邊界保持有效。
- 完成清單的目前排序與 ID 索引由 `DownloadListState` 擁有。歷史首批與後續按需載入均限 100 筆；排序變更從全體歷史重新取得首批，後續以同一排序游標續讀，筆數的 `+` 表示尚有未載入紀錄。時間排序使用 timestamp／ID tuple seek；標題／集數排序保留 UTF-16 ordinal 語義，query-only collation 不寫入 schema。單筆完成與後續頁採排序插入；清除會使在途頁失效，刪除 tombstone 阻止延遲結果復活。排序偏好不屬於下載 execution input。完成投影移除活躍項目後釋放對應 projection；歷史載入 Task 僅保留到 UI 套用完成，shutdown 仍只等待背景讀取。判重獨立查詢 CID 索引，不依賴 UI 已載入的頁面。
- 下載項目的分區圖示與操作提示沿用既有 UI 屬性，只在分區或按鈕型態改變時重新解析資源，避免一般進度與活動更新同步往返 UI thread。語言仍依既有設定要求重啟後套用。

- 對既有 task 的 durable command 必須先載入 aggregate、執行合法 transition、以 optimistic version 寫入 SQLite，再發布 committed snapshot。若先更新 UI，crash 後 UI 與可恢復狀態會分裂。
- 新 task 必須先持久化，才能加入 UI projection 或交給 queue。commit 完成後，原始 UI caller 的 cancellation 不得遺棄 handoff；queue runtime 不可用時由 post-commit dispatcher 持久化 typed failure，不能留下沒有 durable 結果的 task。
- Runtime 不得從 mutable UI model 或 lossy history 重建 Domain task。`DownloadTask.Restore` 只允許 SQLite materializer 與 legacy migration adapter 使用。
- 使用者要求的 audio／video／danmaku／subtitle／cover 由 Domain `DownloadContentSelection` 表達；舊字串 map 只存在於 dialog、SQLite 與 NRBF compatibility boundary。
- 選擇與執行必須保留四個不同語義：`Requested` 是使用者意圖、`Available` 是已知資源能力、`Finalized` 是使用者確認後可建立 task 的動作、`Result` 是檔案執行證據。不得用 playback presence、空集合或 null 同時代替這些狀態。
- `DownloadPreparationService` 只有在 requested content 含 media 時查詢 playback／quality；subtitle／danmaku／cover-only 準備仍可取得必要 metadata，但不得觸發 media stream discovery。
- 列表批次準備必須保留原始 typed input：`ep` 只準備指定集，`ss`／`md` 保留原整季範圍；候選頁在 playback／產物準備前由同一 owner 決定，找不到指定集必須明確失敗。`SourceEpisodeId` 是 metadata 原始集數身份，與可跳轉為普通影片的 playback identity 分開，僅供當次準備使用且不寫入相容 JSON。詳情頁仍依使用者目前的頁面選擇與「下載全部」處理，不套用列表的單集限制。
- `PreparedDownload` 以允許的輸出組合描述 media capability，而不是把 audio／video presence 當成可獨立選擇。DURL 只支援 video-only 與 audio+video，不支援 audio-only；`DownloadActionPlanner` 是 page selection 與 finalized action 的唯一 owner，空 selection 不得建立 task。`DownloadContentConflictResolver` 只處理 media capability／quality 衝突；media 不可用時保留獨立動作，並由明確的 continue／skip 決策收斂。同一下載操作中的純 lower-quality substitutions 必須在 task 入列前由 planner 收集，顯示一次含每頁實際替代品質的 batch decision；接受或略過只能作用於該畫面列出的頁面，其他類型的 content conflict 不得被這個批次決策吞掉。後續 refresh 不得改變已確定的 transport、quality、codec 或 audio／video intent。
- `DownloadActionClaims` 只描述實體輸出占用、SQLite admission 與 reservation-key 恢復共用的 action-level 契約；固定粒度為 media、subtitle、danmaku ASS、danmaku XML、cover、NFO。SQLite 必須由 persisted `DownloadContentSelection` 與 `nfo_request` 重建同一組 claims。
- `DownloadTaskAdmissionService` 是唯一的下載判重 owner，並在同一個 serialized admission boundary 內檢查 persistence-backed active task 與 completed history。身份只有 CID 加五個頂層內容選項（音訊、影片、彈幕、字幕、封面）；畫質、codec、路徑、字幕軌與檔案是否仍存在都不參與判斷。一般下載略過相同完成紀錄；明確的重新下載只忽略完成紀錄，仍不允許建立相同的 active task。`DownloadListState` 與 UI collections 都只是 projection，不能作為重複證據。
- output admission 必須使用 `IPhysicalOutputPathResolver`，以同一實際路徑識別 symlink／alias。資料庫啟動投影只比較表與欄位，不重新解讀舊記錄的輸出路徑或 reservation key。不同 CID 的重疊 claim 由前置路徑分配與 admission transaction 拒絕；重新解析出的 resolution、codec 或 transport 差異不是新的 media action，需要不同媒體規格時使用明確的重新下載策略。投影無法保留既有資料時必須保留原庫備份，並只在使用者明確確認後建立空白資料庫。
- 通知只由發起操作的 ViewModel 依 counts 與 planning stop reason 發布一次，policy 不擁有通知。
- 啟動恢復、新增與續傳只傳 `DownloadTaskId`，不得輪詢 UI collection。啟動查詢同時提供 Domain snapshots 與 projections；runtime decision 只用前者。
- 續傳與重試規則由 Domain `DownloadTask.Resume`／`Retry` 判定，包含拒絕仍帶有 legacy provenance 的 task；Desktop 不得預讀狀態或自行選擇 transition。Application 在既有 mutation gate 內載入並執行規則，optimistic conflict 後重新驗證；已排隊的續傳回傳原 snapshot，不寫入或發布變更事件。

### Execution 與 retry

- `DownloadExecutionContextFactory` 是 immutable `DownloadExecutionInput` 的唯一 owner，只能從 committed Domain snapshot 與當次 settings 建立 context，不得擷取 page／projection 的 discovery `PlayUrl`。Pipeline 每次執行都先由既有 file service 對 pending publication 做同一份指紋恢復，再凍結最新 committed snapshot，不能只在啟動時認領已移動的成品。它必須同時凍結 transfer-file mapping 與 completed keys；`ResolvePlaybackStage` 在 staging adoption 後由兩者交集及實體完整性恢復已完成的 DASH component。有尚未完成 media component 時才依 finalized transport、quality、codec 與 audio fresh resolve；resolved payload 與後續 refresh 只存在於該 execution context。
- `DownloadMediaContract` 只驗證尚未完成的 finalized transport component 與其 quality／codec／audio；同一來源可以同時提供 DASH 與 DURL，但只有 finalized transport 參與本次執行。已確定的 DASH 影片與獨立音訊可以分別來自網頁及 API，每個保留自己的來源與下載地址；DURL 仍必須由單一 payload 完整提供。不得要求來源再次提供已完成且有效的 DASH component。
- 若所有可用來源都無法完整滿足尚未完成的 finalized selection，`DownloadPlaybackResolver` 必須回傳 `download.playback.selection-unavailable` typed failure，由 pipeline 原樣持久化，不得讓 expected availability drift 冒泡成 `download.runtime.failed`。API response error、transport failure 與 caller cancellation 保留各自語義。缺少舊 contract 的 unfinished task 必須重建，不得猜測 fallback；已完成且有效的 selected artifact 在普通 refresh 與重啟續傳時都不因新來源缺少該 stream 而撤銷或重新下載。
- Pipeline 依序執行 typed stages；每個 stage 以 typed result 保存 failure taxonomy，失敗立即停止並由 typed state writer 更新狀態。不得用 empty／null success sentinel 隱藏錯誤。Presenter／projector 只按 `DownloadTaskId` 更新 UI；`DownloadListState` 只公開穩定 read-only collection。
- 啟動時先核對已移動的未決交付。即將排入執行佇列且只剩暫存檔的任務，由 `DownloadExecutionContextFactory` 在執行開始時核對指紋，移動前再次核對，避免啟動時重複讀取整份媒體。已核對的未決主媒體可以離線完成交付。
- `DownloadExecutionContextFactory` 依任務中已登記的路徑區分可重用和缺失的成品。缺檔只在本次執行列為待補，持久化紀錄仍保留原鍵與路徑，直到原位置補登成功。原路徑有損壞或無法讀取的檔案時停止並提示使用者，交付時仍禁止覆寫。公開目錄的同名 `.download` 旁檔不屬於任務。完成交易前再比對成品的長度與最後寫入時間。
- 主媒體已交付且有效時略過播放來源解析、影音傳輸與混流。字幕只下載缺失的軌道，預設字幕可從現有字幕軌產生。ASS、XML 同時缺失時共用一次彈幕來源，只缺一種時保留另一種，兩份檔案的擷取時間可能不同。補檔失敗不得把原有交付項目降為可略過的無資源結果。
- ASS、SRT 在任務私有目錄內使用短暫存檔名，寫完並移動後才登記完成鍵。續傳時只重用有完成鍵且路徑相符，或經未決交付指紋確認的暫存文字檔。彈幕 XML 仍須驗證完整結構，單次執行內相同路徑、長度及最後寫入時間的檔案可沿用結果。
- `ValidateStage` 由實際 published／staged file 證據推導 requested media／subtitle／danmaku／cover 的 `Succeeded`、`NoResource` 或 `Failed`；未 requested 的 action 不建立 result entry，planning 中由使用者跳過的 page 不進入 execution。至少一個 requested action 成功才可進入 finalize。單一 action 無資源不等於 transport／解析／寫入失敗，所有 action 都沒有輸出則以 typed not-found failure 結束，不得寫入成功歷史。
- `ValidateStage` 通過後保存不可變的動作結果與待交付清單。登記新附檔、更換主媒體或重新驗證時，先前的結果失效。`FinalizeStage` 確認至少一項已成功的動作仍有成品，再由 `DownloadTaskFileService` 依清單先交付附檔、最後交付主媒體。若恢復時有已核對指紋但尚未移動的檔案，先完成這筆未決交付，再補交其他檔案。每次移動前檢查暫存檔，完成交易前核對所有已登記的成品。
- Coordinator 統一管理 typed retry／refresh／source switch，每次嘗試指定一個主來源。自適應模式可將不同分片派給已驗證的備援來源。失敗來源會退出本次分片排程，不在 backend、RPC caller 或外層另開整檔重試預算。
- `DownloadTransferCoordinator` 建立每次傳輸的 `DownloadTransferAttempt` lease，統一處理 pause、active guard、progress persistence 與 throughput watchdog。Lease 結束先撤銷 callbacks，再取消並 await worker；舊 lease 的 progress 不得更新後繼 attempt，任何錯誤路徑都不得留下 writer。一般退出與 pause（包含 active guard 觀察到的 pause）都必須在 worker 停止後提交最後接受的 progress，才能確認 Paused；caller cancellation 不得提交舊 progress。Domain Cancel 重播不產生第二次 transition；Application 在 mutation gate 內拒收 terminal task 的遲到 progress。
- 無 checkpoint 且未設定限速的新傳輸會並行探測最多三個主／備來源，每個來源最多三秒、64 KiB，依實際 body 吞吐排序。已有 partial 或完成檔時保留來源 affinity，不為測速丟棄恢復證據。第一個可用來源若具有自適應多來源所需的驗證資訊，最多再等 200 ms 收集其餘結果。暫停與取消會中止等待。
- 自適應模式下，只有同一媒體軌首次嘗試且並行上限至少為 2 時，才可合併不同 authority 的來源。須同時確認有效的 206 位元組範圍、相同總長度、相同強 ETag 及相同開頭 64 KiB（較短者為完整內容）的 SHA-256。這些檢查依賴可信任的 CDN 正確標示版本，無法證明未取樣的所有內容都相同。主來源正式解析的位址、長度或強 ETag 若與探測不符，改用原有單來源路徑。各來源使用各自解析後的請求標頭，探測樣本、額外 URL 和標頭只留在本次嘗試的記憶體中。
- `AdaptiveSourcePool` 先量測主來源 250 ms 或 4 MiB 的實際回應資料，再以共用的分片佇列試用其他來源。收到首筆備援資料後至少觀察 600 ms，尚有來源未取樣時延至最多約 2 秒。總吞吐量增幅若低於 15%，新分片回到主來源，已分配的區間繼續完成。有可比較的來源時約每 20 秒重新評估。依各來源的忙碌讀取數與平滑速率分派 Worker，並按單一讀取的實測速度限制下一片的大小，所有來源仍共用原任務的並行和限速預算。
- 多來源模式下每次寫入前先核對回應的強 ETag、位元組範圍、總長度和編碼。備援來源版本不符或來源傳輸失敗時，在本次嘗試中排除該來源，原 Worker 接手該片尚未寫入的區間。取消、磁碟錯誤、主來源版本變更及所有來源都失敗時仍交給既有傳輸流程處理。續傳紀錄維持主來源身分和已提交的區間，格式不變。
- 在設定頁啟用自適應高速下載模式（`HighSpeedDownloadMode`）時，會將每項任務的並行分片上限（`Split`）設為 16，使用者之後可自行調整。支援 Range 且可確認資源版本時，下載器依實測吞吐量調整同時工作的 worker 數及後續分片大小。關閉此模式會保留目前的 `Split`，沿用依檔案大小與 `Split` 預先分片的排程。
- 自適應高速下載模式下，若 `Split` 至少為 2，且同一任務的 DASH 音訊與影片都需要下載，兩者可並行傳輸，共用任務的並行分片上限與單一任務限速。兩個檔案各自驗證資源版本、記錄續傳位置，進度按任務彙總。關閉模式或 `Split` 為 1 時，音訊與影片依序下載。
- Windows 上自適應模式的新下載使用一般檔案，避免完成時將稀疏檔案轉回一般檔案造成額外等待。這會提早占用磁碟空間。既有續傳檔沿用原本的檔案屬性和檢查點格式。
- `BuiltinRangeSchedulingPolicy` 是分片備份決策與成本預算的唯一 owner；coordinator 為一次 logical transfer 建立它，重試及換源共用剩餘額度。分片只持有 ephemeral network activity，持久化位置仍由既有 chunk／checkpoint 擁有。單一 observer 以近期 network-read time 的平滑速度、目前 peer 中位數及預計剩餘時間挑選拖尾分片；舊完成樣本會過期，磁碟／限速等待不算 network time。預估至少節省十秒且縮短 25% 才啟動備份；沒有 peer 時只容許對絕對低速分片作有界探測。相近速度的 peers 不互相競爭。
- 每次 logical transfer 的 speculative body 額度為 `min(初始剩餘量, max(20 MiB, 初始剩餘量 / 10))`；先預留整個候選範圍，等待敗方退出後按實際讀取量結算並歸還未用額度。最多同時一個備份，單次緩衝最多 20 MiB；成功後冷卻十秒，未勝出的備份將冷卻依序延長至 20／40／80 秒。調度、read deadline 與 checkpoint 共用注入的 monotonic `TimeProvider`；競爭執行仍先校驗版本、停止原 writer，再單次提交，不由 policy 寫檔或另行重試。
- Watchdog 用 monotonic clock、實際 response-body 讀取 bytes、啟動寬限與連續低速窗口辨識 `SlowSource`；續傳驗證、sequential 與 speculative reads 共用讀取計量，不能以 committed／UI progress 代替 network throughput。即使伺服器仍持續滴流也可切換來源。只在等待 network read 時判定，local disk／checkpoint 工作不算慢源；有使用者總體或單傳輸限速時停用低速推定與額外測速。所有主備來源及一次 refresh 用完後回傳 typed failure，不能無限循環。
- Playback metadata query 的 transient API-code／HTTP retry 只由 `VideoStreamApi` 擁有，最多重送一次；成功 response 缺少 requested quality 是 planning availability，不得由 preparation 再發出五次相同查詢。
- TLS 例外辨識由 Infrastructure 負責，回傳穩定錯誤碼；本地化文案由 Desktop Presenter 按精確代碼選擇，未知代碼保留通用提示，不得只按 TLS 前綴推定原因。
- Built-in resume 必須先比較 resource identity；沒有 strong validator 時，重用前必須逐段比對所有已保存 bytes。Mismatch 回報 `ResumeRejected`，coordinator 清除該 transfer artifacts 後，同地址最多重試一次。
- Cancellation 保持 cancellation，不得轉成 failure 或 retry。來源切換前必須停止舊 transfer 並清除該 identity／target／sidecars；teardown 或 cleanup 失敗要 fail closed。
- `DownloadTransferState.HasLegacyProvenance` 是升級前未完成工作的唯一分類規則；bootstrap 只刪除該 task 的私有 staging 目錄，Canceled task 完成刪除，其餘 task 標為永久 `download.transfer.legacy-backend-removed` Failed history。不得讀取、搬移、刪除或遷移 staging 外的舊 partial files、GID、remote state 或 custom endpoint；resume guard 與 UI action 必須由同一分類規則拒絕此類 task。

### Artifact 與完成邊界

- 來源、partial、resume sidecar 與 completed key 在所有必要 stage 通過前都是 retry checkpoint。Artifact、mux、validation、cancellation 或 durable completion 失敗都必須保留。
- `DownloadArtifactWriter` 是產物操作入口；字幕、彈幕與 NFO 的協定／轉換／寫入各由專用 writer 負責，封面留在入口。所有 writer 共用既有 state writer 的 durable claims；`DownloadArtifactIdentity` 擁有 transfer／artifact key 格式，`DownloadArtifactFailure` 擁有共用錯誤分類，不建立額外 registry 或 DI 模組。
- `DownloadOutputLayout` 是 media、subtitle、danmaku、NFO、cover 邏輯輸出路徑與 file-family mapping 的唯一 owner；stage 與 physical path resolver 擁有 I/O、完整性、發布與實體 identity，不得各自複製 suffix／image 規則表。
- 無效 transfer artifact 必須先完成實體清理，才能撤銷其 completed key。同一 key 的所有 artifact 都清理成功才可更新 durable state；任何清理失敗都保留 completed evidence 並 fail closed。
- FFmpeg 只能發布已驗證輸出，且不得因一般非零 exit code 推定來源損壞。只有 fail-on-error decode 的明確證據才可撤銷對應 completed key、identity 與 source。
- 多段 DURL 的已知來源時長必須傳入 concat 清單，不能以容器估計時長重建下載時間線。已知時長且 ffprobe 確認實際映射的 H.264／AAC stream 初始化資料、參數與 time base 相同時，在同一 FFmpeg process 完成 fail-on-error decode 驗證與無損合併，不解析硬體 encoder，也不在合併失敗後改作有損轉碼。缺少時長或不符合此相容契約的來源沿用轉碼路徑；probe failure 保留 typed failure，不作為來源損壞或換 encoder 的理由。
- FFmpeg 在最終 mux 前以獨立的封面命令把實際輸入內容標準化為單幀 JPEG，再於唯一一次影音 mux 寫入 `attached_pic`；不得按下載副檔名猜測 codec，也不得為封面二次複製或重寫完整 MP4。中間 JPEG 必須在 mux operation 返回前清理，轉換失敗以 `download.cover.convert` 與影音 mux 失敗分流；本地成品的 seekability 以中段／片尾解碼驗證，不以 `+faststart` 搬移 `moov` 作為契約。
- 只有 finalize 成功提交 Domain `Completed` 後，既有 file service 才能清理該任務的精確來源與 sidecars。
- 完成交易在同一 SQLite store 將 task 的 staging identity 移交至 `download_staging_cleanup`，清理成功並確認後才移除這份責任；它不列出活躍檔案，也不與活躍 task 同時持有同一份路徑權威。完成歷史刪除／清空不影響待清理責任。Bootstrap 在 runtime 啟動前重試這些精確私有目錄；清理或確認失敗保留責任，沿用 staging token、ownership marker、session lock 與禁止 redirected directory 的檢查，不猜測或掃描其他來源位置。
- `FfmpegProcessRunner` 是 FFmpeg concurrency、timeout、cancellation 與 process tree 的唯一 owner。
- 必須轉碼時，`FfmpegHardwareEncoderDetector` 以內嵌 PNG 的單幀編碼驗證硬體可用性，按既有候選順序選擇，並只快取已完成探測的可用／不可用結果；取消、程序無法啟動與逾時不快取。探測沿用同一 process runner 與 encoder arguments，不建立實體輸出。只有明確的 `EncoderUnavailable` 允許影音轉碼回退 CPU；輸入、輸出、權限、逾時、未知失敗與空產物都立即停止，保留來源。

### Runtime lifecycle

`DownloadComposition.AddDownloadModule()` 是唯一註冊入口。Application 的 lookup／catalog／scheduler／state／output-reservation capability interfaces 必須解析到同一個 `DownloadTaskApplicationService` singleton；consumer 依賴需要的窄介面，不得因此建立平行 state owner。Queue gateway 的 queue／availability interfaces 必須解析到同一 singleton；bootstrap hosted service 的 service／hosted aliases 也必須共用同一 singleton。拆成不同 instance 會產生第二套 state、queue、start／stop 或 dispose owner。

## Built-in transfer security boundary

- Download runtime 只建立 in-process `BuiltinTransferBackend`；不得啟動、連線或封裝外部下載器。
- `DownloadOrchestrator` 擁有 worker 啟停，`DownloadTransferCoordinator` 擁有重試與換來源清理，`BuiltinTransferBackend` 只執行單次傳輸，不維護額外的啟停或重置狀態。
- Credential header 屬於 task，且只可給 exact HTTPS `bilibili.com` host／subdomain；其他 host 不得收到。禁止 downgrade 與 credential cross-origin redirect。
- 每個 range response 必須精確符合要求的 `206 Content-Range`、總長度與 resource identity；任何 mismatch 都 fail closed 為 `ResumeRejected`。
- Range ledger 是續傳的唯一真相。完成前所有區間必須無重疊、無缺口且各自到達終點，才可將 `.download` 原子邊界移成完成檔。
- Range worker 可對慢分片進行一次受控的 speculative execution：同 URL、相同 strong validator、精確 Content-Range；每個 transfer 同時最多一個備份 Range、最多 20 MiB 記憶體。備份先在私有記憶體完整接收及驗證，只有停止並 join 原 writer 後才能寫入 ledger 對應區間；progress 只計算首次提交的 bytes。備份 transport failure 不撤銷可用 primary，任何 resource identity mismatch 必須 fail closed。沒有 validator 的傳輸不猜測資源相同，保留單 Range 並以整個 attempt 安全切換來源。
- `BuiltinRangeDownloader` 以單一 observer 處理分片備份與每秒 checkpoint，共用 worker cancellation 及一個 timer；observer 完成後才保存最後 checkpoint 或關閉檔案。`BuiltinRangeCheckpoint` 封裝既有 partial-file JSON trailer 的讀寫、大小限制及 range-plan 驗證；它不排程、不重試、不決定是否可續傳。Checkpoint failure 取消並 await workers，不以第二個 loop 或 semaphore 建立平行生命週期。File mapping、resume metadata、completed keys 與既有 publication journal 保持唯一 owner，不建立第二個 download DB 或 path registry。

## Layer rules

### Domain

- 不依賴 UI、HTTP、SQLite、FFmpeg、settings 或 logging implementation。
- 所有 state transition 由 aggregate method 驗證。

### Application

- 不依賴 Avalonia 或 Desktop presentation types。
- Contract 使用 Domain 或 Application DTO；`DownloadTaskApplicationService` 是下載狀態 command 的唯一 owner。
- Committed event 只能在 store 成功後發布；cancellation、error taxonomy、retry decision 必須可測。

### Infrastructure

- 實作 Application ports，不依賴 Desktop types 或 UI collections。
- 現行 owner 以本文件的 current map 為準；ownership 搬移必須先有 adapter／migration 與測試，再移除舊 owner。

### Desktop

- 擁有 Views、ViewModels、typed navigation、dialogs、dispatcher、projections 與 app lifecycle。
- View 只取得 read-only projection；background runtime 不得讀寫 UI collection 取得工作。
- 下載提交立即更新 runtime 的 Domain snapshots；綁定中的狀態、進度與 activity 投影由既有 UI dispatcher 有序套用，投影 owner 在非同步 dispose 時停止並 drain 待處理更新。UI 更新失敗不得改變已提交 command 的結果。未變 metadata 不重建 projection，activity-only 更新保留尚未落盤的 live progress。同一 task 的待呈現 live progress 合併為最新值並保留速度峰值；只有不改變 progress 的活動中提交可沿用該樣本，持久化進度或終態提交會撤銷舊樣本。已提交狀態與 activity 仍依序套用，不得隨進度樣本一起丟棄。
- `ImageLoader` 由 Source 與 Image 的掛載／移除事件擁有載入生命週期；未掛載不啟動載入，移除先撤銷並取消目前 operation。重新掛載只重啟尚未完成的來源；已載入的 Bitmap 保留，舊 operation 不可覆蓋新來源或載入狀態。

## Compatibility invariant

- 既有 JSON property 與 migration 保持可讀；SQLite records、unfinished tasks、partial files、GID、completed keys 與 resume data 不可遺失。
- Bilibili envelope、WBI、DURL 與 protobuf contract 由 deterministic fixtures 保護。Live probe 只提供清理後的時點證據，不能取代 fixtures，也不得保存 credential、raw response 或 account value。
- QR callback 只允許 HTTPS Bilibili host；只有 parent-domain Cookie 可離開隔離 session。合併 callback 與 `Set-Cookie` 後，必須 atomic persist、reload 並通過 `/nav isLogin=true`，才能顯示成功或取代原登入檔。
- 舊 Cookie JSON 缺少 wire-value marker 時，保持既有編碼語意。
- XAML resource URI、compiled binding 與 typed route rename 必須有 UI smoke coverage。
- 任何跨層搬移都先建立 adapter／migration，再移除舊 owner。

## Executable defenses

- Project／module direction：`tests/DownKyi.Architecture.Tests/ProjectDependencyTests.cs`、`ModuleBoundaryBaselineTests.cs`、`LocalModuleWiringArchitectureTests.cs`
- Repository knowledge／composition：`tests/DownKyi.Architecture.Tests/AgentEnvironmentArchitectureTests.cs`、`script/audit-module-boundaries.ps1`
- Bilibili contracts：`tests/DownKyi.Architecture.Tests/BilibiliApiInventoryArchitectureTests.cs`、`script/audit-bilibili-api.ps1`
- Secrets：`script/scan-secrets.ps1`
- Host／XAML／composition：`tests/DownKyi.Desktop.Tests/UiSmokeTests.cs`、`tests/DownKyi.Tests/LocalModuleCompositionTests.cs`

Boundary tests 使用 ratchet：既有違規只可減少，新增違規會失敗。Baseline 不是豁免。實體行數也不是架構限制；owner 是否合理由責任、依賴方向、failure semantics 與行為 contract 判定。

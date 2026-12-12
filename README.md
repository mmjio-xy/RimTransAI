# RimTransAI｜边缘世界 Mod 汉化工具

RimTransAI 是一款为《边缘世界》（RimWorld）Mod 制作者和汉化者准备的桌面工具。
它从 Mod 中提取英文原文，按游戏使用的翻译键组织条目，供你批量翻译、逐条校对，再写入 Mod 的 `Languages` 目录。

翻译可以交给兼容 OpenAI 接口的服务，也可以在本机运行 Hy-MT2 模型。
两种方式共用同一个工作台，校对时可以直接编辑译文，也可以导出 Excel 分工处理。

[安装与构建](#安装与构建) · [快速开始](#快速开始) · [本地翻译服务](#本地翻译服务) · [翻译文件输出](#翻译文件输出) · [架构与目录](#架构与目录) · [测试](#测试)

## 核心能力

| 任务 | 工作台提供的功能 |
| --- | --- |
| 选择 Mod | 管理多个来源目录，按名称或包 ID 搜索，查看封面、作者、支持版本和依赖 |
| 提取原文 | 按游戏版本和加载规则分析 Def 定义、补丁、继承关系及英文 `Keyed` 文本 |
| 批量翻译 | 合并相同原文，按估算的 Token 数和条目数分批，支持并发和失败后切换模型 |
| 校对译文 | 按状态、标记和关键词筛选，双击编辑，或通过 Excel 导入和导出 |
| 保存与恢复 | 按来源层生成语言文件，写入前备份，写入后回读校验，失败时尝试回滚 |

### 翻译工作台

三栏工作台包含 Mod 列表、信息与依赖面板、翻译表格。图中的示例 Mod 加载了 480 条待翻译文本。
可以先看封面和包 ID 确认选对了 Mod，再用表格上方的状态筛选、搜索框和“只看标记”缩小范围。

![三栏工作台：Mod 封面、480 条翻译条目、状态筛选、搜索框和标记列](assets/screenshots/main-window.png)

## 安装与构建

### 使用 Windows 发布包

从 [GitHub 发布页](https://github.com/mmjio-xy/RimTransAI/releases) 选择 Windows x64 主程序压缩包，解压后运行 `RimTransAI.exe`。
两种包的区别在于是否携带 .NET 运行时：

| 文件名中的标识 | 适用情况 |
| --- | --- |
| `win-x64-native` | 自包含发布，无需另装 .NET 运行时；这里的 `native` 不表示 Native AOT |
| `win-x64-lite` | 依赖本机已安装的 .NET 10 x64 运行时 |

准备好本机的 RimWorld 安装目录和要翻译的 Mod。主程序需要定位游戏的 `Assembly-CSharp.dll`，保存时需要对 Mod 目录有写入权限。
使用远程翻译接口时无需运行本地服务；要在本机推理，请另行准备[本地翻译服务](#本地翻译服务)和模型文件。

### 从源码运行

安装 .NET 10 SDK。[global.json](global.json) 指定 `10.0.405`，允许使用同一功能带内更新的补丁版本。
在仓库根目录打开 PowerShell，执行：

```powershell
dotnet --version
dotnet build RimTransAI.sln -c Debug -p:UsedAvaloniaProducts=
dotnet run --project RimTransAI/RimTransAI.csproj -c Debug --no-build
```

首次构建会还原 NuGet 依赖。解决方案同时构建主程序、本地服务和两个测试项目。
如需本地翻译，在另一个终端启动服务窗口：

```powershell
dotnet run --project RimTransAI.LocalTranslator/RimTransAI.LocalTranslator.csproj -c Debug --no-build
```

### 自行发布

以下命令分别发布两个 Windows x64 自包含程序，输出到不同目录：

```powershell
dotnet publish RimTransAI/RimTransAI.csproj -c Release -r win-x64 --self-contained true -p:UsedAvaloniaProducts= -o ./publish/native
dotnet publish RimTransAI.LocalTranslator/RimTransAI.LocalTranslator.csproj -c Release -r win-x64 --self-contained true -p:UsedAvaloniaProducts= -o ./publish/local-translator
```

[主程序项目](RimTransAI/RimTransAI.csproj)已启用单文件发布和原生库自解压。发布精简版时将主程序的 `--self-contained` 改为 `false`，另选输出目录。
[本地服务项目](RimTransAI.LocalTranslator/RimTransAI.LocalTranslator.csproj)使用独立的推理依赖，请保留整个发布目录。

## 快速开始

### 首次设置

打开右上角的“设置”。首次使用时，先确认游戏路径、Mod 来源和翻译接口，再保存设置。

![设置窗口：六类设置导航和基本设置中的目标语言、游戏程序集路径](assets/screenshots/settings.png)

| 设置页 | 需要确认的内容 |
| --- | --- |
| 基本设置 | 选择简体或繁体中文，核对自动探测的 `Assembly-CSharp.dll`，找不到时点“浏览” |
| Mod 来源 | 添加并启用 Mod 自身目录或包含多个 Mod 的上级目录 |
| 多线程设置 | 初次试译可先用单线程；开启并发后可调最大线程数和请求间隔 |
| API 设置 | 添加并启用至少一个 API，填写名称、地址、API Key，并启用至少一个模型 ID |
| 提示词设置 | 先用默认提示词；远程服务可按需自定义，用 `{targetLang}` 代入目标语言 |
| 备份设置 | 建议保留自动备份，确认存储目录、数量上限和压缩级别 |

RimWorld 1.7 可先在游戏根目录查找程序集，旧版本可查看 `*_Data/Managed/`。
程序会检查来源目录本身和它的直接子目录，以 `About/About.xml` 识别 Mod。列表为空时，先检查是否多选了一层目录。

远程接口开启“自动补全路径”时，填写基础地址即可，主程序会使用 `/v1/chat/completions`。
可以调整 API 和模型的顺序。请求失败时，程序会按顺序尝试下一个启用的候选项。

### 试译与校对

1. 在 Mod 列表搜索名称或包 ID，选中目标，核对“Mod 信息与依赖”里的路径。
2. 点击“加载翻译条目”。有缓存时按钮显示“刷新翻译条目”，可在源文件变化后重新扫描。
3. 选择“待翻译”，用原文或 Key 搜索几条有代表性的文本，点击“开始翻译”。
4. 检查译文中的术语、占位符和格式标签。双击译文单元格或点击铅笔图标即可修改。
5. 清空搜索条件，继续翻译剩余的“待翻译”条目。需要中断时点“停止”，出错时查看底部运行日志。
6. 切回“全部”，检查译文和标记，点击“保存”。核对日志中的生成、删除和备份数量，再进入游戏验证。

> **翻译范围和保存范围不同。** “开始翻译”使用当前筛选出的条目，选“全部”可能重新翻译已校对的内容。
> “保存”检查当前 Mod 的全部已加载条目，搜索框不会限制写入范围。

### 用 Excel 协作

加载条目后，点击“导入/导出 Excel”。校对时只修改译文，保留原文、Key、标记列和隐藏的 `_RowId` 行标识。
导入时先核对预览中的更新、删除和未变化条数。确认后回到工作台检查结果，再点击“保存”写入 Mod。

## 本地翻译服务

`RimTransAI.LocalTranslator` 是独立的桌面程序。它用 LLamaSharp 的 CPU 后端加载 Hy-MT2 GGUF 模型，
只监听本机回环地址 `127.0.0.1`。内置提示词将原文译为中文，适合英译简中。

### 启动前

1. 自行准备 Hy-MT2 的 `.gguf` 文件，模型不随程序发布。
2. 运行 `RimTransAI.LocalTranslator.exe`，或使用上面的源码运行命令。
3. 点击“浏览”选择模型。默认路径是服务程序目录下的 `Models/Hy-MT2-1.8B-Q8_0.gguf`。
4. 检查本地端口、上下文长度、单条最大输出 Token 和每批最多文本条数，点击“启动服务”。

![本地翻译服务未启动：浅色卡片中显示服务地址、模型文件和运行参数](assets/screenshots/local-translator.png)

### 服务就绪

状态变为“服务已就绪”后，复制窗口中的服务地址。运行期间配置锁定，换模型或改端口前需要先点“停止服务”。

![本地翻译服务已就绪：正在监听本机端口，模型和运行参数已锁定](assets/screenshots/local-translator-running.png)

回到主程序，在“设置”中按下表配置。若修改过端口，以服务窗口显示的地址为准。

| 配置项 | 本地示例 |
| --- | --- |
| 目标语言 | 简体中文（`ChineseSimplified`） |
| API 名称 | `本地 Hy-MT2`，启用此 API |
| API 地址 | `http://127.0.0.1:18080`，开启“自动补全路径” |
| API Key | `local`，作为主程序要求的非空占位值 |
| 模型 ID | `hy-mt2-1.8b`，启用此模型 |
| 提示词模式 | 使用默认提示词 |

**只想在本机翻译时，请禁用其他远程 API**，避免本地请求失败后自动切换到远程服务。
关闭本地服务窗口只会隐藏到系统托盘。要结束进程，请在托盘菜单中选择“退出”。

### OpenAI 兼容接口

服务实现的是批量翻译所需的接口子集，不接受普通聊天文本。具体约定见 [OpenAiEndpoints.cs](RimTransAI.LocalTranslator/OpenAiCompat/OpenAiEndpoints.cs)。

| 方法与路径 | 用途 |
| --- | --- |
| `GET /health` | 查询状态、模型及后端；就绪返回 `200`，正在加载或加载失败返回 `503` |
| `GET /v1/models` | 获取当前模型 ID；尚未就绪时返回 `503` |
| `POST /v1/chat/completions` | 发送非流式翻译请求，返回保留原键的译文对象 |

下面的 PowerShell 示例先检查状态，再发送一条原文。`content` 是序列化后的 JSON 字符串，响应也需要再解析一次。

```powershell
$base = 'http://127.0.0.1:18080'
Invoke-RestMethod "$base/health"
$body = @{
    model = 'hy-mt2-1.8b'
    stream = $false
    response_format = @{ type = 'json_object' }
    messages = @(@{ role = 'user'; content = '{"Greeting":"Welcome back!"}' })
} | ConvertTo-Json -Depth 5
$reply = Invoke-RestMethod "$base/v1/chat/completions" -Method Post -ContentType 'application/json' -Body $body
($reply.choices[0].message.content | ConvertFrom-Json).Greeting
```

服务读取最后一条 `user` 消息。对象不能为空，键不能重复，值必须是字符串；默认每批最多 50 条，单条最多 12,000 个字符。
不支持 `stream=true`；如果传入 `response_format.type`，只能使用 `json_object`。

遇到 `400` 先检查消息格式和条数；`429` 表示队列已满，可降低并发；`504` 表示推理超时，可缩小批次。
单条推理失败或结果为空时，服务可能保留原文。即使请求成功，也要抽查仍为英文的条目。

## 翻译文件输出

### 目录与格式

输出位置由条目的“来源层”和目标语言决定。通用条目写到 Mod 根目录下，版本条目写到对应的版本目录下。
下例以简体中文为例，展示可能生成的路径；实际文件取决于条目来源，不会为每个 Mod 创建全部目录。

```text
示例Mod/
├── Languages/
│   └── ChineseSimplified/
│       ├── Keyed/
│       │   └── Messages.xml
│       ├── Backstories/
│       │   └── Backstories.xml
│       └── Strings/
│           └── Names.txt
└── 1.7/
    └── Languages/
        └── ChineseSimplified/
            └── DefInjected/
                └── ThingDef/
                    └── Furniture.xml
```

| 条目来源 | 输出规则 |
| --- | --- |
| `Keyed` | 保留 `Keyed/` 下的相对路径，XML 根节点为 `LanguageData` |
| `Defs` | 写入 `DefInjected/<Def 类型>/`，保留 `Defs/` 下的子目录和文件名 |
| 已有 `DefInjected` 路径 | 保留 `DefInjected/` 下的相对路径 |
| `BackstoryDef` | 汇总到 `Backstories/Backstories.xml`，根节点为 `BackstoryTranslations` |
| `Strings` | 保留相对子目录，输出按行组织的 UTF-8 文本 |

例如，英文 `Keyed/Messages.xml` 中的 `WelcomeMessage` 翻译后，目标语言文件中的元素名保持不变：

```xml
<LanguageData>
  <WelcomeMessage>欢迎回来！</WelcomeMessage>
</LanguageData>
```

**保存按目标文件重新生成内容，不是逐行追加。** 只有未排除、状态为“已翻译”且译文非空的条目会写入。
如果某个文件分组没有可写译文但含有排除项，对应旧文件可能被删除。已有人工译文时，请先保留副本。

### 写入与回滚

1. 启用自动备份时，程序先按来源层压缩已有的目标语言目录。应备份的目录未能完成备份时，中止写入。
2. 为将要改写或删除的文件创建临时快照。关闭自动备份后仍会创建快照，但它不能代替长期备份。
3. 把每个文件写到临时文件，再原子替换目标文件，随后回读核对键、译文、列表或文本行。
4. 如果生成器报告文件或节点失败，程序尝试从快照恢复原文件并移除新增文件。若日志显示回滚出错，请检查备份。

原子替换针对单个文件，多个文件之间靠快照回滚。回读成功表示文件内容符合写入预期，不能代替游戏内验证。

### 备份管理

![备份管理：按当前 Mod 筛选，查看版本、备份时间和文件状态，刷新、恢复或删除备份](assets/screenshots/backups.png)

1. 先在主界面选中要恢复到的 Mod，再打开“备份管理”，勾选“仅当前 Mod”并点击“刷新”。
2. 核对包 ID、版本和文件状态。`Root` 表示根目录，`1.7` 等版本号对应独立的来源层。
3. 点击“恢复”并确认。程序会校验 ZIP 文件的 SHA-256，校验通过后再替换目标语言目录。
4. 需要保留副本时，点击“打开备份所在文件夹”。确认不再需要的备份可用“删除”清理。

> **同一包 ID、同一版本有多份备份时，当前恢复逻辑取最新一份**，不按所选行的文件名指定历史快照。
> 要找回更早的译文，请先把所需 ZIP 解压到其他目录，核对内容后再处理。

Windows 默认备份目录为 `%LOCALAPPDATA%\RimTransAI\Backups`，也可以在“备份设置”中指定已有目录。

## 架构与目录

[RimTransAI.sln](RimTransAI.sln) 包含两个桌面应用和两个测试项目。主程序通过 HTTP 调用本地翻译服务，扫描和文件生成不依赖模型进程。

| 模块 | 主要技术与职责 |
| --- | --- |
| 桌面应用 | .NET 10（`net10.0`）、Avalonia 12.1；主程序使用 Semi.Avalonia 和 Material.Icons.Avalonia |
| 界面状态 | CommunityToolkit.Mvvm 负责属性通知和命令，主程序通过依赖注入组织服务 |
| 静态加载 | Mono.Cecil 读取游戏和 Mod 程序集元数据，结合 XML 判断可翻译字段 |
| 翻译客户端 | OpenAI .NET SDK 发送批量请求，按 API 和模型顺序执行失败切换 |
| 本地推理 | ASP.NET Core 提供 HTTP 接口，LLamaSharp 负责 CPU 推理 |
| 测试 | 两个项目使用 xUnit；主程序测试扩展使用 FluentAssertions、NSubstitute 和 coverlet |

### 静态加载引擎

[ModParserService](RimTransAI/Services/ModParserService.cs) 优先调用 [StaticScanService](RimTransAI/Services/StaticScanService.cs)。
单 Mod 扫描同时载入 Core 和目标 Mod，以便解析基类；能识别目标包 ID 时，只向工作台返回该包的条目。
静态引擎不可用时，程序记录原因并回退到旧扫描流程。

[StaticLoader](RimTransAI/Loading/StaticLoader.cs) 按以下步骤对齐游戏的加载规则：

1. 根据游戏版本、`LoadFolders.xml` 和活动 Mod 条件选择加载目录，避免把所有版本的 `Defs` 混在一起。
2. 收集定义并检查 `MayRequire` 等条件。活动列表已知时跳过不满足条件的定义，条件无法判定时保留候选。
3. 将定义合并到统一 XML 文档，依次应用可静态求值的补丁，再按 `ParentName` 合并继承字段。
4. 根据程序集字段信息构造翻译键。`TKey` 可指定短路径；列表元素优先用 `TranslationHandle` 提供的句柄（handle），没有可用句柄时用数字索引。
5. 另行读取 `Languages/English/Keyed`，将两类结果映射成 `TranslationItem`，供工作台、Excel 和写入服务使用。

### 如何读懂标记

标记提示哪些条目需要人工核对，不代表翻译请求失败。工作台可勾选“只看标记”，导出的 Excel 也保留标记列。

| 标记 | 建议核对的内容 |
| --- | --- |
| `conditional` | 定义或字段带有条件，检查所需的 Mod 是否启用 |
| `unknown_field` | 字段未被当前字段模型识别，确认游戏是否会读取它 |
| `from_unused_version_folder` | 来源可能是未使用的版本目录，核对游戏版本和加载目录 |
| `conflict_loser` | 同一目标的键发生冲突，检查最终生效的候选项 |
| `patch_may_add` | 无法静态求值的补丁可能影响此定义，需对照游戏内结果 |

### 代码导航

| 路径 | 适合从这里开始的工作 |
| --- | --- |
| [RimTransAI/Views](RimTransAI/Views) 和 [ViewModels](RimTransAI/ViewModels) | 修改工作台、设置、译文编辑和备份窗口的交互 |
| [RimTransAI/Loading](RimTransAI/Loading) | 排查目录选择、补丁、继承、字段提取和翻译键生成 |
| [RimTransAI/Services](RimTransAI/Services) | 跟踪 Mod 发现、翻译分批、接口切换和 Excel 导入导出 |
| [TranslationWriteService](RimTransAI/Services/TranslationWriteService.cs) 和 [FileGeneratorService](RimTransAI/Services/FileGeneratorService.cs) | 检查写前备份、路径映射、原子替换和回读校验 |
| [BackupService](RimTransAI/Services/BackupService.cs) | 检查备份元数据、哈希校验、保留数量和恢复逻辑 |
| [RimTransAI.LocalTranslator](RimTransAI.LocalTranslator) | 修改服务窗口、HTTP 接口、翻译队列和模型推理 |

产品版本统一维护在 [Version.props](Version.props) 的 `RimTransAIProductVersion` 中，发布标签使用 `v<产品版本>`。
SDK 版本由 `global.json` 单独约束，打包命令见[发布工作流](.github/workflows/publish.yml)。

## 测试

先完成上面的 Debug 构建。运行整个解决方案的测试，或只运行与改动相关的项目：

```powershell
dotnet test RimTransAI.sln -c Debug --no-build

# 只运行主程序测试
dotnet test tests/RimTransAI.Tests/RimTransAI.Tests.csproj -c Debug --no-build

# 只运行本地翻译服务测试
dotnet test tests/RimTransAI.LocalTranslator.Tests/RimTransAI.LocalTranslator.Tests.csproj -c Debug --no-build
```

- 改动扫描规则时，在 [Loading 测试](tests/RimTransAI.Tests/Loading)中加入最小 XML 样例，断言翻译键、原文和来源。
- 改动保存流程时，检查 [写入测试](tests/RimTransAI.Tests/Services/TranslationWriteServiceTests.cs)中的写前备份和失败回滚场景。
- 改动本地接口时，核对 [OpenAI 兼容接口测试](tests/RimTransAI.LocalTranslator.Tests/OpenAiEndpointsTests.cs)中的请求与响应约定。

部分[验收测试](tests/RimTransAI.Tests/Loading/AcceptanceTests.cs)依赖本地游戏安装和官方语言包。`.local/` 下的语料不随仓库分发。
在已准备语料的环境中，可先设置 `$env:RT_REQUIRE_FIXTURES = '1'`，让缺少必要语料的验收用例明确失败。

## 已知限制

- **静态语义有限。** 单 Mod 扫描不等于按玩家完整加载顺序运行游戏，跨 Mod 依赖、运行时修改和动态生成内容可能导致多报或漏报。
- **自定义补丁。** 引擎无法求值任意自定义 `PatchOperation`。遇到相关标记时，应检查补丁条件和游戏中实际出现的文本。
- **代码生成的 Def。** 当前主要依靠白名单和程序集字符串常量等启发式线索归因，不能据此证明对应对象一定存在。
- **文件已保存但游戏未生效。** RimWorld 1.7 可能优先读取目标语言目录中的 `.tar` 归档。检查运行日志里的归档提示和实际加载层。
- **Windows 写入失败。** 先检查目录权限和文件占用。360 安全卫士可能拦截未签名的 `RimTransAI.exe` 写入 Mod 目录；确认程序来源可信且有对应拦截记录后，可将该程序加入信任列表。
- **调试日志含原文。** 开启调试模式后，详细日志可能包含提示词、完整请求和原始响应。提交问题前请先脱敏。

## 路线图

以下是后续改进方向，不代表当前版本已实现：

- 在现有[离线键对比](RimTransAI/Services/RuntimeOracleComparison.cs)基础上接入真实游戏运行时桥接，以游戏实际导出的键作为对照基准（oracle）。
- 扩大代码生成 Def 的识别范围，用更多可验证的样例区分动态生成内容和 XML 提取遗漏。
- 打磨工作台的标记说明和来源定位，让校对者能从异常条目找到对应的字段或补丁。
- 改善翻译中断、写入失败和回滚异常后的恢复操作，明确哪些结果已保留、哪些步骤需要重试。

## 许可证

本项目采用 [GNU GPL v3.0](LICENSE)。

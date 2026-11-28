# ImageManager2

<p align="center">
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet" alt=".NET 8">
  <img src="https://img.shields.io/badge/Avalonia%20UI-12.0-8B44AC" alt="Avalonia UI 12">
  <img src="https://img.shields.io/badge/ONNX%20Runtime-1.26%20GPU-005CED" alt="ONNX Runtime GPU">
  <img src="https://img.shields.io/badge/Semantic-Qwen3--VL%20(768d)-FF6A00" alt="Qwen3-VL">
  <img src="https://img.shields.io/badge/Database-SQLite%20WAL-003B57?logo=sqlite" alt="SQLite WAL">
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D6?logo=windows" alt="Windows">
  <img src="https://img.shields.io/badge/License-MIT-green" alt="MIT License">
</p>

**ImageManager2** 是一款面向大规模个人图库与二次元素材的 **AI 驱动本地多媒体管理工具**，基于 `.NET 8 + Avalonia UI 12 + SQLite WAL` 构建。集成了 **Qwen3-VL 自然语言搜图、SSCD 局部框选找原图、PixAI / WD14 自动打标、Kaloscope 3.0 画师识别与自定义角色/画师样本库、多级虚拟合集与虚拟化瀑布流**，所有核心检索与推理均在本地离线完成。

## 界面预览

### 主界面：多级虚拟合集、筛选排序与横向瀑布流
![ImageManager2 主界面预览](assets/preview-main.jpg)

### 局部框选以图搜图（找原图 / 找相似内容）
![局部框选以图搜图界面](assets/preview-region-search.jpg)

### 自定义识别库管理（Kaloscope 3.0 画师库 & PixAI 角色库）
![自定义识别库管理界面](assets/preview-custom-library.jpg)

---

## 核心特性

### 1. 五合一多维检索引擎
- **三色条件胶囊 Tag 搜索**：搜索栏采用直观的 **绿（必含 · AND）/ 蓝（任选 · OR，与绿组交集）/ 红（排除 · NOT）** 三色胶囊，自动按 `绿 → 蓝 → 红` 归组排列，配合光标跟随（共现连点期间原地锁定防漂移）的联想/共现弹窗与一键「无标签」筛选，彻底避免含空格/括号/横杠标签的语法冲突。
- **Qwen3-VL 自然语言搜图 & 语义图搜图**：基于 `Qwen3-VL-Embedding-2B`（MRL **768 维** L2 归一化向量），通过独立 Python CUDA Worker 批量推理，精准理解复杂中文长句、多属性组合、动作构图与图内文字，空闲 90 秒自动释放显存。
- **SSCD 局部框选找原图**：内置 `SSCD (disc-mixup 512d)` 拷贝检测模型，支持在图片上直接拖动框选局部区域或拖入裁切图反查高清原图。
- **多维相似图与精确去重**：支持感知哈希多哈希投票（aHash + dHash + wHash）、氛围签名、颜色签名多模式找相似图，以及 MD5 精确去重。
- **AI 标签推荐**：可选接入 DeepSeek API，输入自然语言描述自动映射推荐本地图库标准标签。

### 2. 本地多模型 AI 打标与自定义识别库
- **自动化双模型打标流水线**：支持 `SingleModel`（仅 PixAI）与 `Ensemble`（PixAI v0.9 + WD14 SwinV2 v3 内容分级）两种模式，内置本地中文 Tag 映射表自动替换，全程后台队列执行，无需逐张审核。
- **Kaloscope 3.0 画师识别与自定义识别库**：集成 `Kaloscope 3.0`（DINOv3 ViT-B/16，FP16 ONNX）与独立**自定义识别库管理器**，支持：
  - 为**自定义画师库**和**自定义角色库**分别导入样本、构建版本化向量快照；
  - 一键增量/全局重匹配与标签重命名全库联动；
  - **人工删标抑制防回填**：手动删除误匹配的自定义角色或画师标签后自动记录抑制规则，后续重跑识别不再误回填。

### 3. 图库组织与虚拟合集
- **多级虚拟合集（Virtual Folders）**：支持无限层级嵌套合集，可将跨磁盘、跨目录的图片按人物/作品/画师灵活归类，完全不改动原文件物理位置。
- **物理目录治理**：文件夹树与面包屑导航、归档目录管理、`FileSystemWatcher` 实时监听外部文件增删并自动补算哈希、**媒体移动与断链重链（Media Relink）**。
- **评分与展示筛选**：支持年龄分级筛选、个人星级评分筛选与多维度排序快照。

### 4. 高性能浏览与多媒体支持
- **双视口与三种布局**：支持**分页模式 / 连续流模式（Continuous Display）**，提供 **Grid（网格）**、**Vertical Masonry（竖向瀑布流）**、**Horizontal Justified（横向等高自适应瀑布流）** 三种虚拟化布局与平滑滚轮。
- **多格式媒体支持**：原生支持常见静图、动图（GIF/WebP）、**视频（FFmpeg 抽帧与原画帧缓存）** 与音频封面预览，内置独立大图/视频预览窗。
- **多级缩略图缓存**：内存 + 磁盘多级缓存，支持自定义缓存目录与启动期缓存路径迁移。

### 5. 效率工具与个性化
- **右侧详情与批量标签编辑**：实时查看分辨率、大小、标签、分级、评分与所属合集，支持多选批量打标/删标。
- **右键在线搜图**：一键上传至 SauceNAO / IQDB / ascii2d / trace.moe。
- **批量剪贴板复制**：多选后 `Ctrl+C` 以系统文件拖放格式复制，可直接粘贴到 QQ、微信或资源管理器。
- **个性化配置**：深色/浅色主题、自定义背景壁纸、自定义快捷键、显存上限与会话空闲释放配置。

---

## 技术栈与 AI 模型总览

### 核心技术栈

| 组件 | 技术选型 | 说明 |
| --- | --- | --- |
| 运行时与框架 | `.NET 8` + `Avalonia UI 12.0` + `CommunityToolkit.Mvvm 8.4` | 桌面端 MVVM 与编译绑定 |
| 数据库 | `SQLite`（`Microsoft.Data.Sqlite` + `Dapper`，WAL 模式） | 元数据、标签、虚拟合集与版本化向量存储 |
| 图像与多媒体 | `SkiaSharp 3.116` + `FFmpeg` | 缩略图解码、感知哈希、视频抽帧与原画缓存 |
| 本地推理引擎 | `ONNX Runtime 1.26 (GPU)` + 独立 Python CUDA Worker | ONNX 进程内直跑 + Qwen3-VL 子进程隔离推理 |

### AI 模型职责一览

| 能力模块 | 模型名称 | 运行时 | 输出 / 规格 |
| --- | --- | --- | --- |
| 自动打标 & 角色特征 | `PixAI Tagger v0.9 ONNX` | ONNX Runtime (GPU) | 标签置信度 + 角色嵌入向量 |
| 内容分级 | `WD SwinV2 Tagger v3` | ONNX Runtime (GPU) | 全年龄 / 敏感 / 成人分级 |
| 画师风格识别 | `Kaloscope 3.0 Preview` | ONNX Runtime (GPU, FP16) | 256 维画师嵌入 + 44,129 类分类头 |
| 局部框选找原图 | `SSCD (sscd_disc_mixup)` | ONNX Runtime (GPU) | 512 维拷贝检测特征向量 |
| 自然语言 & 语义搜图 | `Qwen3-VL-Embedding-2B` | Python CUDA Worker (`fp16 + sdpa`) | **MRL 768 维** L2 归一化向量（批量建库） |
| AI 标签推荐（可选） | `DeepSeek API` | HTTPS | 自然语言描述转本地标准 Tag |

---

## 快速开始

### 环境要求

- **操作系统**：Windows 10 / 11（64 位）
- **开发/运行环境**：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- **GPU 加速（推荐）**：NVIDIA 独立显卡（支持 CUDA 12.6，用于 ONNX GPU 与 Qwen3-VL 推理）
- **视频支持（可选）**：将 `ffmpeg.exe` / `ffprobe.exe` 放置于仓库 `libffmpeg/` 目录或加入系统 `PATH`
- **Qwen3-VL 语义搜索运行时**：Python 3.12（独立精简虚拟环境，见下方目录结构）

### 构建与运行

```bash
# 还原依赖
dotnet restore ImageManager2.sln

# 编译解决方案
dotnet build ImageManager2.sln --nologo

# 运行桌面客户端
dotnet run --project src/ImageManager.App
```

首次启动会在 `%LocalAppData%\ImageManager\config.json` 生成配置，数据库（`data.db`）、缩略图缓存、AI 模型与运行时默认位于你设置的缓存目录（默认 `C:\ImageManagerCache\`，可在软件内随时修改）。

---

## 模型与运行时准备

将各模型权重与精简 Python 环境放入当前缓存目录（`<CacheDirectory>`）：

```text
<CacheDirectory>/
├── data.db
├── models/
│   ├── pixai/
│   │   ├── model.onnx
│   │   └── selected_tags.csv               # 含 zh_name 中文标签列
│   ├── wd14/
│   │   ├── model.onnx
│   │   └── selected_tags.csv               # 含 zh_name 中文标签列
│   ├── kaloscope3/
│   │   ├── kaloscope3_v1_fp16.onnx         # FP16 混合精度 ONNX
│   │   └── class_mapping.csv               # 亦可回退读取程序目录 tag-mappings/kaloscope3/class_mapping.csv
│   ├── sscd/
│   │   └── sscd-disc-mixup-512-v1.onnx     # SSCD 拷贝检测 ONNX
│   └── qwen3-vl-embedding-2b/
│       ├── model.safetensors               # Qwen3-VL-Embedding-2B 权重
│       ├── config.json
│       └── tokenizer / processor 文件
└── runtimes/
    └── qwen3-vl/
        └── .venv/
            └── Scripts/python.exe          # 精简 Python 3.12 CUDA 环境（torch + transformers + qwen-vl-utils + pillow + numpy）
```

### 所有模型官方下载地址

| 用途 | 模型名称 | 官方下载来源 | 放置目录 | 说明 |
| --- | --- | --- | --- | --- |
| AI 自动打标 & 角色特征 | `deepghs/pixai-tagger-v0.9-onnx` | [Hugging Face](https://huggingface.co/deepghs/pixai-tagger-v0.9-onnx) | `models\pixai\` | 首次打标支持自动下载，需覆盖中文 `selected_tags.csv` |
| 内容分级（Ensemble 模式） | `SmilingWolf/wd-swinv2-tagger-v3` | [Hugging Face](https://huggingface.co/SmilingWolf/wd-swinv2-tagger-v3) | `models\wd14\` | 首次打标支持自动下载，需覆盖中文 `selected_tags.csv` |
| 画师识别（Kaloscope 3.0） | `heathcliff01/Kaloscope3.0-preview` | [Hugging Face](https://huggingface.co/heathcliff01/Kaloscope3.0-preview) | `models\kaloscope3\` | 需导出/转换为 `kaloscope3_v1_fp16.onnx` |
| 局部框选找原图（SSCD） | `facebookresearch/sscd-copy-detection` (`sscd_disc_mixup`) | [GitHub](https://github.com/facebookresearch/sscd-copy-detection) | `models\sscd\` | 需将官方 `sscd_disc_mixup` 导出为 `sscd-disc-mixup-512-v1.onnx` |
| 自然语言 & 语义搜图 | `Qwen/Qwen3-VL-Embedding-2B` | [魔搭社区 ModelScope（国内直连）](https://modelscope.cn/models/Qwen/Qwen3-VL-Embedding-2B) / [Hugging Face](https://huggingface.co/Qwen/Qwen3-VL-Embedding-2B) | `models\qwen3-vl-embedding-2b\` | 配合 `runtimes\qwen3-vl\.venv` 运行，推理脚本已内置在程序 `workers\` 目录 |

### 中文 Tag 映射表

仓库的 [`tag-mappings/`](tag-mappings/) 目录已内置完整中文标签映射表：

- `tag-mappings/pixai/selected_tags.csv`
- `tag-mappings/wd14/selected_tags.csv`
- `tag-mappings/kaloscope3/class_mapping.csv`

手动下载模型后，将对应 `selected_tags.csv` 复制覆盖到 `<CacheDirectory>\models\pixai\` 与 `<CacheDirectory>\models\wd14\` 即可启用中文标签自动替换。

### 向量索引生成说明

自然语言搜图、语义图搜图、氛围/颜色相似图与 SSCD 局部找原图均在 **「设置 → 相似搜索向量索引」** 窗口统一构建：
- 支持按**全部图库**或**指定文件夹（可选包含子文件夹）**增量生成或完全重建；
- `Qwen3-VL 语义 (768维)` 采用 16 张/批批量推理，支持随时暂停/继续/取消；执行 **完全重建** 时会自动清理对应范围内的历史旧语义向量并覆盖写入。

---

## 核心工作流

### 1. AI 打标与自定义识别流水线

```text
图片文件
  ├── [Ensemble 模式] WD14 SwinV2 v3 ──► 内容分级（全年龄 / 敏感 / 成人）
  ├── PixAI v0.9 ──► 原始标签 + 角色特征向量 ──► CSV 查表替换中文
  ├── Kaloscope 3.0 ──► 256 维画师嵌入向量
  └── 自定义识别库匹配（角色库 + 画师库）
        └── 过滤人工删除抑制表（Suppression）──► 写入 SQLite 并标记 Done
```

### 2. Qwen3-VL 语义建库与自然语言检索

```text
ImageManager.App (UI / VectorIndexService / SimilarImageService)
        │  ISemanticEmbeddingService
        ▼
Qwen3VlEmbeddingService (Infrastructure/Search)
        │  stdio JSON-Lines（懒启动 + 90 秒空闲自动退出释放显存）
        ▼
workers/qwen3_vl_worker.py (Python CUDA fp16 + sdpa)
        │  动态分辨率保比例（max_pixels=65536）→ MRL 768 维 L2 归一化
        ▼
SQLite ImageEmbedding（按 ModelKey / ModelVersion 隔离）→ 内存向量快照精确点积
```

---

## 三色条件胶囊 Tag 搜索说明

搜索栏内置**三色结构化条件胶囊**（自动按 `绿 → 蓝 → 红` 归组）与末尾输入联想区，统一满足：

$$\text{结果} = (\text{全部绿胶囊}) \land (\text{任一蓝胶囊}) \land \neg(\text{任一红胶囊})$$

| 胶囊类型 | 逻辑语义 | 快捷操作 |
| --- | --- | --- |
| **绿胶囊（必含）** | 全部绿胶囊必须同时满足（AND） | 输入联想点选或直接回车自动添加 |
| **蓝胶囊（任选）** | 蓝胶囊之间为 OR，且**只在绿胶囊结果内部收窄**（无绿胶囊时为纯 OR） | 点击已有胶囊或共现项循环切换 |
| **红胶囊（排除）** | 排除包含任一红胶囊标签的文件 | 输入 `-标签` 回车或点击胶囊切换 |
| **无标签（灰）** | 筛选当前范围内尚未打任何标签的文件 | 点击弹窗右上角「无标签」或输入 `-every` 回车 |

- **编辑与触发**：点击胶囊本体可在 `绿 → 蓝 → 红` 间切换，点 `×` 或在空输入区按 `Backspace` 删除；选好条件后点击 **「搜索」** 或按 `Enter` 统一执行检索。

---

## 项目架构

项目采用严格的**四层单向依赖架构**，并在各层内部按**六大垂直业务子域（Vertical Feature Slices）**组织：

```text
src/
├── ImageManager.Common/          # 零依赖通用工具与常量
├── ImageManager.Core/            # 纯领域模型、无 UI 业务规则与服务契约接口
│   ├── Catalog/                  # 排序快照、展示筛选、目录操作范围规则
│   ├── Search/                   # 语义嵌入契约、相似搜索格式化
│   └── Models/ & Services/       # 核心领域模型与接口
├── ImageManager.Infrastructure/  # SQLite、ONNX GPU、SkiaSharp、缓存、FFmpeg、Qwen3-VL Worker 适配
│   ├── Catalog/                  # 拆分的元数据读/写/标签仓储
│   ├── Search/                   # Qwen3VlEmbeddingService、布尔 DSL 与共现查询仓储
│   ├── Media/                    # 哈希仓储、缩略图与视频原画帧缓存
│   └── Services/                 # 自动打标、Kaloscope、SSCD、向量索引与快照管理
└── ImageManager.App/             # Avalonia MVVM 桌面应用（除组合根外仅依赖 Core 接口）
    ├── Catalog/                  # 文件夹树、虚拟合集侧栏、目录交互控制器
    ├── Gallery/                  # 分页/连续流、虚拟化瀑布流、大图预览控制器
    ├── Search/                   # 搜索工作区、Tag 联想、相似与局部搜图协调器
    ├── AutoTag/                  # 后台任务中心与自动打标协调器
    ├── Recognition/              # AI 弹窗工厂、自定义识别库与抑制同步
    ├── Media/                    # 媒体移动传输与感知哈希预计算
    └── Workers/                  # 内置 Qwen3-VL Python 推理脚本（随编译输出）
```

---

## 验证与自动化测试

项目包含完整的单元测试、基础设施集成测试以及 `ArchitectureBoundaryTests` 架构门禁测试（自动守卫四层依赖边界、防泄漏与单文件体量上限）：

```bash
# 全量编译（须 0 错误）
dotnet build ImageManager2.sln --nologo

# 运行全量测试（含架构门禁测试）
dotnet test ImageManager2.sln --no-build --nologo --verbosity minimal
```

---

## 许可证

本项目基于 [MIT License](LICENSE) 开源发布。

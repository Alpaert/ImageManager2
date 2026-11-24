# ImageManager.Infrastructure 层约束规则

本规则适用于 `src/ImageManager.Infrastructure/` 下的数据访问、推理服务、图像处理、缓存与媒体模块。

## 1. 零 UI 依赖

- 严禁引用 `ImageManager.App` 或任何 `Avalonia` UI 控件程序集。
- 确需向 UI 线程调度回调或发送状态事件时，仅可使用 `ImageManager.Core.Services.IDispatcher` 或 `CommunityToolkit.Mvvm.Messaging.IMessenger`。

## 2. 按垂直业务切片组织实现

- 新增服务、推理器或仓储实现时，不再继续平铺堆入根级 `Services/`（已 40+ 文件），应按 `Catalog/`、`Search/`、`AutoTag/`、`Recognition/`、`Media/` 业务子目录就近归类。
- 拆分存量超大类（如 `ImageMetaRepository.cs`、`LibraryBuilderService.cs`、`AutoTagPipelineService.cs`）时，优先将拆出的专职实现放入对应业务切片子目录。

## 3. 仓储职责隔离

- `ImageMetaRepository.cs` 已处于冻结状态，禁止继续向其中塞入新的业务查询或领域逻辑。
- 新增持久化能力应放入专职 Repository；调整存量元数据时，优先面向 `IImageMetaReadRepository`、`IImageMetaWriteRepository`、`IImageTagRepository`、`IImageHashRepository` 拆分独立实现，避免把总接口当作万能口袋。

## 4. SQLite 与原生资源安全

- SQLite `IN (...)` 批量参数查询必须分块执行（严控单批变量数量不超过 SQLite 参数上限，通常每批不超过 500~900）。
- 多表或多步关联写入（如删除后批量重写配置、元数据与标签同步）必须包裹在数据库事务中，保证崩溃或异常时的原子性。
- `SKBitmap`、`SKImage`、ONNX `InferenceSession`、`IDisposable` 推理输出及可复用张量缓冲区必须确保 `using` 释放与并发锁保护（避免 `Dispose` 与推理线程竞态）。
- 向量检索、相似度计算或归一化方法禁止在共享输入数组上隐式就地修改调用方传入的向量数据；如需归一化，应在副本上计算。

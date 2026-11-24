# ImageManager.Core 层约束规则

本规则适用于 `src/ImageManager.Core/` 下的所有领域模型、服务契约接口、消息定义与无 UI 领域规则。

## 1. 纯契约与纯内存领域层边界

- 严禁引用 `ImageManager.Infrastructure`、`ImageManager.App`、`Avalonia` 或 `Microsoft.Data.Sqlite`。
- 严禁在 `Core` 层直接执行数据库查询、网络请求、文件大规模写入或图像/音视频编解码重型 I/O；仅允许纯内存计算、契约接口定义与跨组件消息。

## 2. 承载跨端共享的无 UI 领域规则

- 凡是不依赖 `Avalonia` UI 框架的纯计算规则、操作范围模型、展示筛选规则及排序快照逻辑（需供桌面端 `ImageManager.App` 与局域网服务端 `ImageManager.LanServer` 共享），应放在 `ImageManager.Core` 对应业务切片子目录中。
- 禁止为了共享而让外部工程跨目录硬链 `ImageManager.App` 下的 `.cs` 文件。

## 3. 告别扁平堆砌，按垂直切片组织

- 新增接口、模型与消息优先归入 `Catalog/`、`Search/`、`AutoTag/`、`Recognition/`、`Media/` 业务切片子目录，不再无序追加到平铺的根级 `Services/`（已 48 个接口）或 `Models/` 目录中。
- 存量中小接口文件无需为改目录而盲目搬家，可在重命名、拆分接口或大改时顺手归位。

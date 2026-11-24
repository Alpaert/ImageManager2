# ImageManager.App 层约束规则

本规则适用于 `src/ImageManager.App/` 下的所有 View、ViewModel、Control、Service、Converter 与 Helper。

## 1. 严禁新增跨层引用与无 UI 规则驻留

- 除 `App.axaml.cs`（DI 组合根）及既有历史白名单文件外，`ImageManager.App` 内任何 `.cs` 文件严禁新增 `using ImageManager.Infrastructure` 或直接引用 `ImageManager.Infrastructure.*` 具体实现类。
- 需要新基础设施能力时，必须先在 `ImageManager.Core` 定义服务接口与模型，再在 `App.axaml.cs` 注册注入。
- **无 UI 业务规则禁止留在 `App` 层**：凡是不依赖 `Avalonia` 视觉控件的通用排序、筛选、范围解析或批处理规则，一律下沉至 `ImageManager.Core` 或 `ImageManager.Infrastructure` 对应业务切片中，避免阻碍桌面端与 `ImageManager.LanServer` 跨端复用。

## 2. 严禁服务定位器（Service Locator）

- 禁止在 View、Control、ViewModel 或 App Service 中新增 `App.Services.GetService`、`App.Services.GetRequiredService` 或直接访问 `App.Services`。
- 所有服务依赖一律通过构造函数显式注入，或由上层通过工厂方法 / 事件 / `IMessenger` 传入。

## 3. 薄 View 代码后置（`.axaml.cs`）原则

- `.axaml.cs` 仅负责纯视觉树与交互宿主逻辑：窗口生命周期、焦点与快捷键路由、动画、指针与拖拽坐标命中计算、弹窗显示协调。
- 严禁在 `.axaml.cs` 中直接编写文件目录枚举、文件复制/删除、图像编解码、数据库读写或后台批处理流程编排；此类逻辑必须下沉至 ViewModel 或独立 Service。

## 4. `MainWindow` 与 `MainWindowViewModel` 冻结与组合式工作台演进

- **组合式工作台（Composite Shell + Workspaces）演进方向**：`MainWindow` 与 `MainWindowViewModel` 的目标定位是轻量外壳（仅管顶层布局、全局快捷键路由与工作区组装）；新增或拆出的主界面功能按业务工作区组织（如 `FolderSidebar`、`SearchWorkspace`、`GalleryViewport`、`DetailPaneViewModel`、`BackgroundTaskCenter`），跨工作区优先通过 `IMessenger` 强类型消息或最小事件契约通信。
- 禁止向 `MainWindowViewModel` 新增构造函数参数（当前硬上限 **37 个**），禁止新增 `MainWindowViewModel.*.cs` 分部文件（当前硬上限 **21 个**）。
- 新增主界面独立子功能模块时，应仿照 `DetailPaneViewModel` 的模式封装为独立子 ViewModel（通过 `IMessenger`、事件或最小接口契约协作），避免继续膨胀主类状态。
- 修改 `MainWindow.axaml.cs` 时，新增独立交互逻辑须抽离为专用的交互控制器（Controller / Helper）类，禁止继续拉长 `MainWindow.axaml.cs`（由 `ArchitectureBoundaryTests` 行数棘轮守卫）。

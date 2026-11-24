# tests/ 测试工程约束规则

本规则适用于 `tests/` 目录下的所有单元测、集成测试与架构守卫测试。

## 1. 统一使用 `xUnit`

- 所有新增单元测试与集成测试必须写入 `ImageManager2.sln` 内已有的 `*.UnitTests` 或 `Infrastructure.IntegrationTests`（标准 `xUnit` 工程），确保 `dotnet test ImageManager2.sln` 能够直接发现并执行。
- 根据待测目标选择合适归属：UI/ViewModel/架构边界逻辑放入 `ContinuousDisplay.UnitTests` 或对应专题 `*.UnitTests`；SQLite/文件系统/推理集成逻辑放入 `Infrastructure.IntegrationTests`。

## 2. 禁止新建 `Exe` 控制台测试工程

- 禁止继续新增 `OutputType=Exe` 的独立自写控制台测试项目；既有早期 `*.Tests` 控制台工程仅作兼容保留，新用例一律进入标准 `xUnit` 工程。

## 3. 架构门禁不可擅自放宽

- `ContinuousDisplay.UnitTests/ArchitectureBoundaryTests.cs` 中的程序集依赖断言、服务定位器禁止检查、构造函数参数上限、`MainWindowViewModel` 分部文件上限以及 `.cs` 行数阈值与历史棘轮白名单属于工程硬护栏。
- 未经用户明确同意，严禁通过上调阈值、扩大白名单或绕过检查的方式来“修复”门禁测试红灯；正确做法是按分层与体量规则拆分代码（重构减重后允许顺手收紧白名单与上限）。

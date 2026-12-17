[中文说明](#中文说明)
# PalaceDB

PalaceDB is a Windows desktop editor for CastleDB .cdb game data files. It provides a spreadsheet-style interface for editing structured game data.

> PalaceDB's source code, tests, and documentation were generated with AI coding tools.

<img width="1316" height="790" alt="PalaceDB screenshot" src="https://github.com/user-attachments/assets/fa2a2323-6d9a-45bc-aec6-6a85ab34250f" />

## Features

- Spreadsheet-style editing of `.cdb` files.
- Create, rename, and delete tables, columns, and rows.
- Drag-and-drop row reordering.
- Type-specific cell editors.
- Nested tables with `List` and `Properties` columns.
- Row separators and named groups.
- Table templates for synchronizing column definitions.
- Public enum / flags types shared by several columns, edited in one place.
- Auto-increment integer ID columns and per-row unique `Guid` values.
- Row groups that fold under their separator heading, and columns that can be hidden.
- A table font picked from every text font installed on the machine (icon fonts excluded),
  two text sizes and nine colour schemes, all previewed live in Settings.
- Undo and redo.
- Automatic backups and recovery.
- Reopens the most recent database on start-up; recent files open in their own window.
- Read-only access when the same database is open in another window.
- Shared-folder collaboration: opening a database writes `X.cdb.lock` next to it, so other people opening the same file through OneDrive (or another synced folder) get it read-only while the owner is running or while a crash backup (unsaved work) exists. The lock never expires while the owner is alive; the same Windows account never locks itself out; only a lock whose owner is no longer running (process gone on the same machine, or no heartbeat for 30 minutes from another machine) and that has no backup is taken over automatically.

## Installation

**Requirements:** Windows 10/11 (x64), [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0), and [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/).

1. Download `PalaceDB-1.0-win-x64.zip` from [Releases](https://github.com/Huahuamama/PalaceDB/releases).
2. Extract the archive.
3. Run `PalaceDB.exe`.

Open a `.cdb` file by dragging it into the window or selecting **Open a database...**.

Sample database: [`samples/demo.cdb`](samples/demo.cdb).

## Usage

- Select a table from the sidebar.
- Double-click a cell or press `F2` to edit it.
- Use the toolbar to add rows.
- Right-click row numbers to insert rows or add separators.
- Right-click column headers to insert, edit, convert, or delete columns.
- Click a `List` or `Properties` cell to expand its nested table.
- Use `Ctrl+Z` and `Ctrl+Y` to undo and redo.
- Use `Ctrl+S` to save.

## File Format

PalaceDB uses two files:

| File | Contents |
| --- | --- |
| `.cdb` | Table definitions, column definitions, row data, and separator metadata. |
| `.cdb.meta.json` | Column widths, row background colors, table templates, public type definitions, hidden columns, folded row groups, window position, and theme. |
| `.cdb.lock` | Temporary shared lock while the database is open (account, user, machine, pid, heartbeat). Held while the owner is running (or a crash backup exists); taken over only when the owner is gone and no backup sits next to the file; removed on normal close; not part of the data. |

The `.cdb` format is compatible with CastleDB. Untouched file content is preserved when saving.

## Column Types

| Type | Description |
| --- | --- |
| `Id` | Primary key. Uniquely identifies each row. Must start with a letter or underscore and contain only letters, numbers, and underscores. |
| `Text` | Text value. Supports multiple lines. |
| `Int` | Integer value. |
| `Float` | Floating-point value. Supports percentage display. |
| `Bool` | Boolean value, edited with a checkbox. |
| `Enum` | Fixed set of options, stored as an option index and edited through a dropdown. |
| `Flags` | Bit flags, edited by selecting named options. |
| `Reference` | Reference to an ID in another table. Supports configurable display and icon columns. |
| `Image` | Image file path, displayed as a thumbnail. |
| `File` | File path stored as a string. |
| `Color` | Color stored in `#RRGGBB` format, with a color picker. |
| `List` | List of nested records, displayed in an expandable subtable. |
| `Properties` | Structured nested properties, displayed in an expandable subtable. |
| `Guid` | 13-character identifier generated for every row, including duplicated and pasted rows. Compatible with CastleDB's `Guid.ofInt` encoding. |
| `Formula` | Formula data preserved without a dedicated editor. |
| `Dynamic` | Dynamic data preserved without a dedicated editor. |

## Development

See the [Developer Guide](docs/07-开发者指南-v1.md).

Build:

```bash
dotnet build
```

Run unit tests:

```bash
dotnet test tests/PalaceDB.Core.Tests/PalaceDB.Core.Tests.csproj
```

Run UI tests:

```bash
pip install websocket-client
python tests/ui/test_ui.py
```

UI tests launch the application and interact with its interface through the WebView2 debugging protocol.

# 中文说明

PalaceDB 是一个 Windows 桌面端编辑器，用于编辑 [CastleDB](https://github.com/ncannasse/castle) 格式的 `.cdb` 游戏数据文件，提供类似电子表格的编辑界面。

## 功能

- 以表格形式编辑 `.cdb` 数据。
- 创建、重命名和删除数据表、列和行。
- 拖动行号调整行顺序。
- 根据列类型提供对应的单元格编辑器。
- 支持 `List` 和 `Properties` 嵌套表。
- 支持行分隔线和命名分组。
- 支持表模板，可同步多个数据表的列结构。
- 支持公共枚举 / 标志类型：一份定义被多列共用，改一处全部同步。
- 支持自增整数 ID 列，以及每行唯一的 `Guid`。
- 支持按分隔线标题折叠整组行，以及隐藏 / 显示列（都不改动 `.cdb`）。
- 支持给单元格写纯文本注释：右键 **Add / Edit / Delete Comment**，有注释的格子右上角
  带红色角标、鼠标悬停只看注释（注释存在 side-car，不写进 `.cdb`、不产生未保存标记）。
- 支持换表格字体（列出本机全部文本字体，图标字体除外，中文单独分组）、调字号、换配色，
  设置窗口内即时预览；字体只作用于表格，菜单和对话框不受影响。
- 支持撤销和重做。
- 自动备份与数据恢复。
- 启动时自动打开最近编辑过的数据库；最近文件在新窗口中打开。
- 同一数据库在多个窗口打开时，后续窗口以只读模式运行。
- 支持共享目录（OneDrive 等）多人协作：打开文件时在同目录写 `X.cdb.lock` 锁定，其他人打开同一个文件时只读（持有者运行中一直上锁，即使没有备份；有崩溃备份时也一直上锁）。锁不会在运行期间过期；同一个 Windows 账户不会把自己锁住；只有持有者已不在运行（同机进程退出，或跨机 30 分钟无心跳）且没有备份的锁才会被自动接管。

## 安装

**运行环境：** Windows 10/11 (x64)、[.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)、[WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。

1. 从 [Releases](https://github.com/Huahuamama/PalaceDB/releases) 下载 `PalaceDB-1.0-win-x64.zip`。
2. 解压到任意目录。
3. 运行 `PalaceDB.exe`。

将 `.cdb` 文件拖入窗口，或点击 **Open a database...** 打开数据库。

示例文件：[`samples/demo.cdb`](samples/demo.cdb)。

## 基本操作

- 左侧侧栏是三个标签页：**Tables**（表列表）、**Types**（公共枚举 / 标志类型）、**Columns**（当前表的列），
  一次只展开一个，点标签切换。
- 双击单元格或按 `F2` 编辑。
- 使用工具栏添加行。
- 右键行号可插入行或添加分隔线。
- 右键列标题可插入、编辑、转换或删除列。
- **Types** 页管理公共枚举 / 标志类型，**Columns** 页切换列的显示 / 隐藏。
- 点带标题的分隔线标题条即可折叠 / 展开它下面那一组行。
- 单击 `List` 或 `Properties` 单元格展开嵌套表。
- 使用 `Ctrl+Z` 和 `Ctrl+Y` 撤销和重做。
- 使用 `Ctrl+S` 保存。

## 文件格式

PalaceDB 使用两个文件：

| 文件 | 内容 |
| --- | --- |
| `.cdb` | 数据表定义、列定义、行数据及分隔线信息。 |
| `.cdb.meta.json` | 列宽、行底色、表模板、公共类型定义、隐藏列、折叠的行分组、窗口位置和配色。 |
| `.cdb.lock` | 打开期间的临时共享锁（记录账户、用户、机器、进程号、心跳）：持有者运行中或有崩溃备份时一直有效，仅在持有者已停止且没有备份时可被接管，正常关闭时删除；不属于游戏数据。 |

`.cdb` 与 CastleDB 格式兼容。保存时会保留未修改的文件内容。

## 列类型

| 类型 | 说明 |
| --- | --- |
| `Id` | 主键列，用于唯一标识数据表中的每一行，格式为字母或下划线开头的字母、数字和下划线组合，或**纯数字**（`0`、`123`、`007`）。 |
| `Text` | 文本列，支持多行文本。 |
| `Int` | 整数列。 |
| `Float` | 浮点数列，支持百分比显示。 |
| `Bool` | 布尔值列，以复选框形式编辑。 |
| `Enum` | 枚举列，值以选项索引存储，通过下拉列表选择。 |
| `Flags` | 位标记列，可通过勾选选项组合多个标记。 |
| `Reference` | 引用列，存储目标数据表中的 ID，并通过下拉列表选择引用对象。支持指定显示列和图标列。 |
| `Image` | 图片路径列，存储图片文件路径，并在单元格中显示缩略图。 |
| `File` | 文件路径列，存储文件路径字符串。 |
| `Color` | 颜色列，以 `#RRGGBB` 格式存储，支持调色板选色。 |
| `List` | 列表列，用于存储一组嵌套记录，可展开为二级表格编辑。 |
| `Properties` | 属性列，用于存储结构化的嵌套属性，可展开为二级表格编辑。 |
| `Guid` | 标识符列，每一行生成独立的 13 位标识符（复制行、插入行、粘贴行也会换新值），编码方式兼容 CastleDB 的 `Guid.ofInt`。 |
| `Formula` | 公式列，保留原始数据，不提供专用编辑器。 |
| `Dynamic` | 动态类型列，保留原始数据，不提供专用编辑器。 |

## 开发

开发文档：[Developer Guide](docs/07-开发者指南-v1.md)。

编译：

```bash
dotnet build
```

运行单元测试：

```bash
dotnet test tests/PalaceDB.Core.Tests/PalaceDB.Core.Tests.csproj
```

运行 UI 自动化测试：

```bash
pip install websocket-client
python tests/ui/test_ui.py
```

UI 测试会启动实际程序窗口，并通过 WebView2 调试协议操作界面。

# 平台插件契约

三个宿主在启动时向 Rust 内核申请当前平台的 `ui` 服务。随包清单 `shared/ui-plugins.json` 的 `profiles.<platform>.ui` 指向一个稳定的插件 ID。插件条目声明平台、服务名、契约版本和平台入口。更换插件时，将实现和清单一起打包。一个平台可以打包多个实现，每次启动一个。

三端共用 RH Cordis v0.1.1 的 `rh-cordis` 运行时。Harness 将当前 profile 选中的条目挂载为 Cordis 服务提供者，平台对应宿主能力，整数 ABI 对应服务版本 `<abi>.0.0`。Cordis 激活后发布入口，宿主按精确服务版本取得入口并载入平台界面。设置页从相同的服务绑定判断本机启用状态，未选中的条目仍来自随包清单。`kernel/Cargo.lock` 固定上游提交。[RH Cordis v0.1.1 源码](https://github.com/RailgunHamster/rh-cordis/tree/v0.1.1)

| 平台 | 默认实现 | 平台入口与生命周期 |
| --- | --- | --- |
| Windows | `HarnessPortable.Ui.Wpf.dll` | 宿主先运行 Velopack 安装钩子，再在 STA 主线程进入插件。托管入口为程序集限定类型名，提供公开静态方法 `int Run()`。原生入口为随包 DLL 文件名。 |
| macOS | `HarnessPortableUi.framework` | 普通启动从签名 App 的 `Contents/Frameworks` 载入选中的 framework，在主线程进入插件。安装更新时单独复制出的宿主直接运行更新助手。 |
| Android | `ComposeUiPlugin` | 宿主用 APK 的类加载器创建实现 `AndroidUiPlugin` 的公开无参类。每次 Activity 创建时调用 `attach(activity, savedState)`，销毁时调用 `detach()`。实现可以设置原生 View、Compose 或其他渲染内容。 |

两个桌面宿主使用相同的原生插件入口 `int32_t hp_ui_run_v1(void)`。插件负责事件循环、窗口和清理，返回值是进程退出码。Rust、C 或其他可以导出该 C 符号的语言均可实现。Android 插件可单独编译为 AAR，依赖仓库中的 `:android-ui-api` 接口库。插件使用 JVM 接口衔接系统生命周期，可以把渲染委托给 JNI。默认 Compose 实现在 `app/src/uiCompose` 中，也可以将另一实现作为 Android 库依赖打包。

## 查看代码插件

三端的「设置 → 代码插件」展示随包清单中的全部条目。启用状态按当前设备的平台和服务配置计算。已启用的实现在前，其次是同平台未选中的实现，其他平台的实现也保留在列表中。清单条目可以填写 `name` 作为显示名称，省略时显示稳定的 `id`。列表只读。

桌面 C 接口 `hp_plugin_catalog_v1` 读取与 `hp_resolve_v1` 相同的清单，返回 JSON 数组。每项包括 `id`、`name`、`platform`、`service`、`abi`、`entry` 和本机的 `enabled`。

## 替换插件

1. 选定服务与平台，例如 `windows` 上的 `ui`。将实现打包到该平台可以加载的位置。
2. 在 `plugins` 中增加一个独立 ID。例如 `{"id":"ui.windows.custom","platform":"windows","service":"ui","abi":1,"entry":"CustomUi.dll"}`。
3. 将 `profiles.windows.ui` 指向 `ui.windows.custom`，重新打包并启动。发布版通过原有的安装和签名流程交付这两项改动。

清单属于应用发行内容。WebDAV 同步处理链接库和用户偏好，密码由各平台既有的凭据存储管理。当前 SSH、浏览器、存储与同步使用各平台已有实现。替换默认界面时，提供方也需要实现该平台的用户操作与自动化契约。

## 构建与验证

需要 Rust 工具链和仓库原有的平台开发工具。Cargo 使用 `kernel/Cargo.lock`。Windows 安装 `x86_64-pc-windows-msvc` 目标。macOS 通用构建需要 `aarch64-apple-darwin` 和 `x86_64-apple-darwin`。Android 使用 NDK `28.2.13676358`，Rust 目标为 `aarch64-linux-android`、`armv7-linux-androideabi`、`i686-linux-android` 与 `x86_64-linux-android`。可用 `rustup target add` 安装对应目标。

- 运行 `cargo test --locked --manifest-path kernel/Cargo.toml` 验证选择规则、ABI 和调用方缓冲区契约。C99 声明位于 `kernel/include/harness_kernel.h`。
- 桌面替换测试使用 `python scripts/test-fixtures/ui-plugins/desktop.py <Windows exe 或 macOS app 路径>`。夹具在临时副本中编译 Rust 插件、修改清单并检查实际宿主的退出码。
- Android 的 `PlatformUiNativeTests` 在专用 `.syncqa` 包中验证原生 View 插件。默认实现另有 Android 原生自动化和跨进程回归。见 [Android 自动化协议](android-automation-api.md)和 [Windows 自动化协议](windows-automation-api.md)。

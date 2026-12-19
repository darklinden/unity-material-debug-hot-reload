# Unity Android Scene Hot Reload

一个面向开发阶段的 Unity Android 场景快速预览工具。

绑定一个正在编辑的 Unity 场景，保存改动后点击 **Build Bundle and Load**：工具把整个场景打成 Android 场景 AssetBundle，发布到本机 HTTP 服务；已经运行在模拟器或手机上的开发 APK 获取并校验新包，在同一个应用进程内切换场景。不需要重新打 APK、安装或手动重启 App。

工具只使用 C#、Unity 构建工具和 `adb`，没有独立的 Python、Node 或 shell 运行时。

## 用途与特点

- **绑定单个场景**：在工具窗口选择场景，例如 `Assets/PlayGround/DemoScene.unity`。
- **整场景更新**：每次点击重建整个场景包，连同场景引用的材质、贴图、网格、模型、prefab 等依赖，不局限于某个演示对象或单个材质。
- **手动触发**：没有文件监听、自动保存、自动重建或实时跟随。只保存文件不会构建、发布或切换场景，只有点击按钮才执行。
- **保留运行进程**：开发 APK 在同一进程内卸载旧场景并载入新场景，不重装 APK。
- **开发包专用**：运行时客户端和网络逻辑只在 Development 构建中生效，不是生产环境热更新方案。
- **完整的开发包入口**：窗口可在 `Install APK` 旁直接 `Build APK`，重新生成包含最新脚本和运行时的开发 APK。

## 使用方法

### 环境与首次准备

1. 使用 Unity 2021.3.40f1 打开工程，并安装 Android Build Support（含 SDK、NDK、OpenJDK）。`adb` 可在窗口中填写路径或自动发现。
2. 打开 `Tools > Scene Hot Reload > Open`。窗口包含绑定场景、场景 Bundle 构建、本地 HTTP 服务以及 adb 设备、隧道、安装和启动区域。
3. 启动模拟器或连接已授权 Android 设备，刷新并选中设备。需要重新生成开发包时点击 `Build APK`；它只构建，不自动安装或启动。构建产物位于 `Build/Android/MaterialHotReloadDemo.apk`，默认被 Git 忽略。构建前须保存绑定场景，未保存时按钮会拒绝构建并提示。
4. 点击 `Install APK` 安装开发包，再点击 `Launch App` 启动。工具窗口保持打开，以提供本地 HTTP 服务。

也可以从命令行构建开发 APK：

```bash
mkdir -p tmp
"/Applications/Unity/Hub/Editor/2021.3.40f1/Unity.app/Contents/MacOS/Unity" \
  -batchmode -nographics -quit -projectPath "$PWD" \
  -executeMethod MaterialHotReload.EditorTools.HotReloadBatch.BuildApk \
  -logFile "$PWD/tmp/build.log"
```

Android 包使用 IL2CPP 后端、ARM64 架构、OpenGL ES 3，并启用开发构建和调试。

### 更新绑定场景

1. 编辑场景或其引用的 prefab、材质等资源，手动保存场景和改动过的资源。绑定场景存在未保存修改时，窗口会提示并禁用场景 Bundle 构建，工具不会代你保存。
2. 点击 `Build Bundle and Load`。按钮会检查绑定场景和就绪设备，自动启动本地服务、准备该设备的 `adb reverse`、确认开发 App 正在运行，然后构建并发布场景包。
3. 设备上的 `Scene Hot Reload` 状态层显示新版本和 `State: Live`，表示新场景已切换。场景对象会按重新进入场景执行 `Awake`、`OnEnable`、`Start` 等生命周期。

按钮要求设备已就绪且开发 App 正在运行；不满足时状态区会报错，不会把仅生成文件显示为已加载。本地服务默认监听电脑的 `127.0.0.1:8087`；若该主机端口被占用，会自动尝试 `8087–8096` 中下一个可用端口，并让 adb 将设备的 `8087` 转发到实际主机端口。

## 场景中可更新的内容

点击按钮会重建整个绑定场景，不需要往场景里额外挂载客户端组件。开发包内的运行时客户端自动启动并跨场景存活。

适合通过场景包更新的内容：

- GameObject 的层级、名称、标签、层、激活状态、位置、旋转和缩放。
- 相机、灯光、渲染器、碰撞体等组件的序列化属性。
- 项目脚本在场景或 prefab 实例上的公开序列化字段。
- 在场景中新增、移除 prefab 实例，以及修改实例的覆盖值。
- 场景引用的材质、贴图、网格、模型等非代码资源的变化，例如只修改并保存材质资产，不需要重新保存场景文件。

场景包由 Unity 按流式场景 AssetBundle 打包，资源依赖由 Unity 一并收集。具体模型、Shader 与管线支持取决于目标平台和当前开发 APK。

## 仍需重建 APK 的改动

场景包不携带可执行代码。以下变化不能通过 `Build Bundle and Load` 生效，需要点击 `Build APK` 重新生成开发包，再安装并启动：

- 新增或修改 C# 代码、程序集、DLL、原生插件，或加入需要重新编译的 Shader 变体。
- 新增当前 APK 尚未包含的脚本组件类型。新拖入的 prefab 可以随场景更新，前提是它引用的脚本已经编译进当前 APK。
- Player 设置、质量/图形设置，以及需要重新生成的烘焙光照、寻路等数据。

`Build APK` 是完整开发 APK 构建入口，只负责构建，不会自动安装或启动；工具也不会在保存脚本时自动触发整包构建。

同进程换场景不是冷启动：静态字段、单例、`DontDestroyOnLoad` 对象和持久化状态可能继续存在，不会回到初始状态。用户脚本在加载期间抛出的异常或原生崩溃也不在自动回滚范围内。本工程用于开发阶段快速查看场景外观、布局和序列化数据的变化，不用于生产环境热更新。

## 工作方式

```text
编辑器：保存场景和资源，手动点击 Build Bundle and Load
  └─ 检查已保存的绑定场景、就绪设备和 App 进程
  └─ 启动本地 HTTP 服务并为选中设备配置 adb reverse
  └─ 将整个绑定场景构建为 Android 流式 AssetBundle（LZ4 分块压缩）
  └─ 以包内容 SHA-256 作为版本，发布到 Library/MaterialHotReload/scene/
  └─ 原子更新 scene/current.json，服务切换内存中的场景清单
                                      │
Android 开发包                         ▼
  └─ 定期查询 GET /scene/current.json
  └─ 下载 GET /scene/bundles/<version>/<file>.bundle
  └─ 校验清单字段、大小、SHA-256 和包内场景路径
  └─ 释放上一包容器并保留当前场景对象
  └─ 在内存中打开新包，通过 SceneManager.LoadSceneAsync 替换场景
  └─ 继续查询服务，等待下一次点击发布
```

- `Runtime/HotReloadSceneClient.cs` 由 `RuntimeInitializeOnLoadMethod` 创建并设置 `DontDestroyOnLoad`，因此可以连续接收新场景。运行时代码由 `DEVELOPMENT_BUILD && !UNITY_EDITOR` 保护。
- `Runtime/HotReloadModels.cs` 定义场景清单和通信路径。
- `Editor/HotReloadSceneBuildService.cs` 负责整场景构建、内容寻址版本、不可变 Bundle 存储和原子清单写入。
- `Editor/HotReloadHttpServer.cs` 只监听本机回环，提供 `/health`、`/scene/current.json` 和版本化 Bundle 下载。清单使用 `no-store`，版本包不覆盖；服务重启后从已发布清单恢复。
- `Editor/MaterialHotReloadWindow.cs` 提供绑定场景、`Build Bundle and Load`、`Build APK`、服务器和 adb 操作。文件夹与内部命名空间沿用工程历史名称，当前功能是场景热加载。
- `Editor/HotReloadProjectSetup.cs` 和 `Editor/HotReloadBatch.cs` 负责开发环境、演示资产和 APK 构建。
- `Editor/HotReloadAndroidBuildPostprocessor.cs` 根据本次构建的实际选项，仅向开发包注入 `INTERNET` 权限和调试用明文网络配置。

设备接收更新时有校验和退避机制：下载失败、截断、大小或哈希不符、清单缺字段或主机不可达时，不会切换到坏内容；主机或服务恢复后继续获取。若候选包大小和哈希匹配但无法作为 AssetBundle 打开，工具会保留当前画面并等待后续有效版本，不会把未成功加载的版本报告为 `Live`。网络重试只发生在设备接收端，不会触发编辑器构建。

## 演示工程

`Assets/PlayGround` 提供用于体验功能的最小场景：

- `DemoScene.unity`：包含蓝色球体、地面、相机、两盏方向灯和 `SceneReloadProbe` 脚本组件，是开发 APK 的初始场景和默认绑定目标。
- `DemoTune.mat` / `DemoGround.mat`：球体和地面的 Standard 材质。修改并保存这些材质后，可以通过按钮在设备上看到外观变化。
- `DemoMarker.prefab`：带 `SceneReloadProbe` 的立方体 prefab，可以拖入绑定场景，随下一次点击出现在开发包中。
- `SceneReloadProbe`：挂在演示对象上的序列化字段示例，用于观察 Inspector 数值随场景包更新。

`HotReloadBatch.SetupDemo` 可重新生成这套演示场景和 prefab；它会覆盖当前演示场景的改动，不应在需要保留的场景编辑成果上随意执行。

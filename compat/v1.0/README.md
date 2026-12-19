# 从两个 Windows x64 版 1.0 升级到 1.0.1

只为这次更名提供的兼容包。常规桌面构建、安装包和 Edge 扩展均不引用本项目。

| 1.0 来源 | 原始更新代码 | 启动升级 |
| --- | --- | --- |
| [SavePop](https://github.com/JavaYIC/SavePop/releases/tag/v1.0.1) | `d23f51e` | 重新启动，等自动检查完成，点「升级并重启」 |
| [SavePop-Desktop](https://github.com/JavaYIC/SavePop-Desktop/releases/tag/v1.0.1) | `344911c` | 在「设置」中点「检查更新」，再点「升级并重启」 |

两个客户端都只查各自仓库的最新正式版，校验固定文件名、下载地址、大小、SHA-256、包中文件清单和程序集版本。将标准桌面 ZIP 直接改名不能完成升级。旧客户端如果已缓存切换前的包信息，请先重新检查更新。

## 构建和验证

需要 Windows x64、PowerShell 7、.NET 10 SDK 以及包含这两个旧提交的仓库历史。请在仓库根目录运行。构建脚本拒绝覆盖已有目录。把 1.0.1 的原始 [便携包](https://github.com/JavaYIC/SavePop-Desktop/releases/download/v1.0.1/SavePop-portable-windows-x64.zip) 放到下方 `portable` 所指位置，两个 1.0 的 ZIP 分别来自 [原仓库](https://github.com/JavaYIC/SavePop/releases/download/v1.0/SavePop-windows-x64.zip) 和 [桌面仓库](https://github.com/JavaYIC/SavePop-Desktop/releases/download/v1.0/SavePop-windows-x64.zip)。

```powershell
$inputs = Join-Path $PWD '.local/compat-input'
$out = Join-Path $PWD ('.local/compat-' + [guid]::NewGuid().ToString('N'))
$portable = Join-Path $inputs 'SavePop-portable-windows-x64.zip'
./compat/v1.0/build.ps1 -PortableArchive $portable -OutputDirectory $out
foreach ($feed in 'SavePop', 'SavePop-Desktop') {
    $archive = Join-Path $inputs "$feed/SavePop-windows-x64.zip"
    ./compat/v1.0/check.ps1 -BuildDirectory $out -PreviousArchive $archive -TestDirectory "$out/check-$feed"
}
```

`check.ps1` 用每个 1.0 包的摘要选择对应的原始源码，在独立目录编译原版更新服务。默认做离线验证，覆盖文件筛选、重入、冲突保护、恢复、旧记录和本机桥接。注册测试只使用随机创建的测试子键。测试不会调用真实桌面程序的安装步骤。

若对应仓库的最新正式版仍是 1.0.1，可在联网的 Windows 测试环境执行以下命令核对实际发布。它只下载、校验、暂存和释放测试资源，不关闭或替换当前进程。

```powershell
$sha = 'b6ee9bf7606a07860ee0254274fcab220b72e9b5158f0f84e813661bf41ca599'
foreach ($feed in 'SavePop', 'SavePop-Desktop') {
    $work = Join-Path $out "check-$feed"
    dotnet "$work/bin/Release/net10.0-windows/Test.dll" live "$work/v1" $sha
    if ($LASTEXITCODE) { throw "Live verification failed for $feed" }
}
```

## 包与兼容边界

- `SavePop-portable-windows-x64.zip` 是 1.0.1 正式版原始文件，SHA-256 为 `860d69489dbdf539223810897b12de548d3d198922b01742d48383ab20ac653f`。手动安装便携版应选此文件。
- `SavePop-windows-x64.zip` 是两个 1.0 更新器使用的同一份兼容包。外层符合旧清单，内嵌原始便携包，解包前会重新验证其摘要。保留 1.0 入口以兼容已有快捷方式和 Edge 注册。下次从旧快捷方式启动时直接转交给已安装的 `SavePop.exe`，不会把更新的版本降回 1.0.1。
- 更新器会保留旧互斥量句柄直至收到启动回执。迁移程序在首次交接时明确指定数据目录，复制记录、备份和设置，保留旧文件与原视频位置。已有冲突时放弃覆盖，启动成功的确认文件由真正的 1.0.1 写入。原始安装器的 Windows 应用列表版本可能仍显示 1.0。
- Edge 扩展文件、下载工具和 .NET 不通过此更新包替换。只在原注册确实属于当前安装、扩展 ID 匹配且新注册不存在时添加新主机名。后续版本从桌面仓库获取。

**下次发版前** 同时检查 1.0 和 1.0.1 的升级路径。桌面仓库 1.0 始终请求 latest，发布更新的正式版会让仍留在 1.0 的用户跳过这次兼容包。两个更新器接受的根目录文件清单不同，常规桌面 ZIP 无法直接兼容旧版。旧仓库可保留 1.0.1 为最后的迁移发布。不要用常规打包脚本的同名产物替换这次已验证的兼容包。

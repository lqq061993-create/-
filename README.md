# 撤回上一步

《城市：天际线 II》的独立撤回模组。左键点击游戏左上角的图标可查看历史，右键点击或按 **Ctrl+Z** 可撤回最近一步。快捷键可在游戏设置中重绑。

## 能撤回什么

- 原版建造、推土机拆除、道路和建筑的升级替换，以及分区涂刷。连续涂刷合并为一步。
- 支持联动的批量拆除可按建筑、管网、地表、树木、摆件和贴花分次恢复。同一步中未勾选的类别可留待下次处理。
- 可暂停、继续或停止回放。面板显示已提交、跳过、未记录和冲突数量。

当前城市的历史可设为 **1–20 步**，默认 10 步。批量快照上限为 **8,000 条**，优先记录管网和建筑。撤回提交的是静态资产重建请求，最终重建由游戏模拟完成。换存档会清空历史。地形改动、路口设施、住户、就业、资金、车辆和市民等模拟状态不在恢复范围内。

原版操作可独立使用。批量拆除联动需要对方接入 [撤回桥接协议](docs/批量拆除联动.md)。原「批量删除」2.7.6 尚未接入该协议。

若早期版本漏导入了旧「批量删除」偏好，可在游戏选项中使用「重新导入旧版设置」。旧版磁盘里实际保存的字段会更新到此模组，包括语言和快捷键。

## 构建与安装

需要 .NET 8 SDK、PowerShell 7、Node.js 18 或更新版本，以及《城市：天际线 II》游戏程序集。目标游戏版本为 **1.7.0f1**，游戏程序集指纹为 **A60B64069C4247A2B6FEFC4CB2D36E3D**。如果指纹或写入接口不匹配，游戏内的撤回写入将停用。

在仓库根目录运行，先把游戏路径替换为本机实际路径。

```powershell
$game = 'D:\Steam\steamapps\common\Cities Skylines II'
$env:CSII_USERDATAPATH = Join-Path $PWD 'dist/_ui_stage'
npm --prefix ui ci
npm --prefix ui run build
pwsh -NoProfile -File ./build.ps1 -GameInstallDir $game
pwsh -NoProfile -File ./tests/verify_cecil.ps1 -GameInstallDir $game
pwsh -NoProfile -File ./tests/run_tests.ps1 -GameInstallDir $game
pwsh -NoProfile -File ./install.ps1 -UserDataPath "$env:USERPROFILE/AppData/LocalLow/Colossal Order/Cities Skylines II"
```

离线单元测试和版本同步检查不需要游戏程序集。

```powershell
pwsh -NoProfile -File ./tests/run_tests.ps1 -Offline
```

构建产物位于 `dist`，运行日志位于游戏用户数据目录下的 `Logs/UndoLastAction.status.log`。首次向 Paradox Mods 发布时使用 `publish.ps1 -Mode Publish`，并将平台分配的独立模组编号写入 `Properties/PublishConfiguration.xml`。`-DryRun` 可验证发布目录。

## 源码来源

基于原「批量删除」2.7.6 的撤回逻辑拆分。原始版本为 `f5901a125ae0fb1a6f9028365375601e1837d5b3`。[原仓库](https://github.com/lqq061993-create/bulk-delete-city2)

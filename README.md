# 会译

会译是给中英文会议使用的 Windows 桌面应用。输入中文即可得到适合说出口的英文，悬停可查看单词的音标和拼音近读。开会时可以看英中字幕，会后可以导入手机录音，生成原始逐字稿、术语校对稿和带录音出处的中文纪要。服务可选 OpenAI 或 DeepSeek。

## 在 Windows 上构建

需要 Windows 10 或 11 及 .NET Framework 4.8。在克隆的仓库根目录打开 PowerShell，运行以下命令。回归测试使用本地模拟服务。

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\build.ps1 -OutputDirectory .\build -Verify
.\build\会译.exe
```

实际翻译时，在程序的「API 设置」中配置自己的服务。需要录音文件导入或会后听写时，可将环境变量 `HUIYI_MEETING_ENGINE` 指向已解压迁移包里的 `会议引擎` 目录。录音和稿件按会议单独保存在本机。[使用说明](使用说明.md) · [开发文档](开发文档.md)

## 在两台电脑上开发

第一次在另一台电脑上工作时，复制本仓库 **Code → HTTPS** 的地址，使用 `git clone` 克隆。两台电脑共用远端 `origin` 和主分支 `main`。开始一项独立修改时，从最新的 `main` 建分支。下面以会议历史功能为例。

```powershell
git switch main
git pull --ff-only
git switch -c feat/meeting-history
```

检查 `git status`，提交本次修改的文件，再用 `git push -u origin HEAD` 推送分支。要在另一台电脑接着同一项工作，先执行 `git fetch origin`，再用 `git switch feat/meeting-history` 切到对应分支并执行 `git pull --ff-only`。两端同时做不同任务时，各开一个分支，通过拉取请求合入 `main`。

公开版本从 `v1.6.0` 开始。应用、测试和构建脚本来自同一版本快照，版本号位于 `VERSION`。[版本记录](版本记录.md) · [内置 CMU 发音词典许可](src/cmudict/LICENSE.txt)

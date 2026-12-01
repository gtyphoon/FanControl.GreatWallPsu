把 **FanControl.Plugins.dll** 放到这个目录。

它是 FanControl 宿主自带的程序集，本仓库不分发。从你的 FanControl 安装目录复制过来即可：

```
<FanControl 安装目录>\FanControl.Plugins.dll  →  src\sdk\FanControl.Plugins.dll
```

`build.ps1` 会优先在这里找；找不到时依次尝试 `..\..\_fancontrol_sdk\app\`、`C:\Program Files\FanControl`，
最后报错并提示。也可以用 `-Sdk "<目录>"` 显式指定。

`*.dll` 已被 `.gitignore` 排除，不会误提交。

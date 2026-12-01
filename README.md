# FanControl.GreatWallPsu — 长城 GW-EPS750SC 电源风扇控制插件（FanControl）

让 [FanControl](https://github.com/Rem0o/FanControl.Releases) 接管**长城（Great Wall）GW-EPS750SC** 电源自带的风扇：走电源的 USB HID 监控口，读写它自己的控制通道，可以跟曲线走、也可以手动拖百分比。

**适用机型：长城 GW-EPS750SC（额定 750 W，带 USB 监控线的版本）**。设备标识 VID `0x04D8` / PID `0x003F`，Product String `GreatWall HID Device`。

> **非官方项目**，与长城电源、FanControl 作者均无关联。协议是自行逆向 + 实机验证得出的，见 [docs/protocol.md](docs/protocol.md)。
<img width="369" height="462" alt="image" src="https://github.com/user-attachments/assets/cf0e09db-f852-4b29-8ca2-89a216ffaa40" />
<img width="771" height="546" alt="image" src="https://github.com/user-attachments/assets/a44be3e6-6ac9-45d7-abb9-8290cebc0360" />

同一个电源的**只读监控**版本（TrafficMonitor 插件）在姊妹项目：[GreatWall-PSU-TrafficMonitor](https://github.com/gtyphoon/GreatWall-PSU-TrafficMonitor)。

---

## 支持范围

| 项 | 值 |
| --- | --- |
| 电源型号 | **长城 GW-EPS750SC**（750 W，带 USB 监控线的版本） |
| 设备 ID | VID `0x04D8` / PID `0x003F`，Product String `GreatWall HID Device` |
| 接口 | 厂商自定义 HID（UsagePage `0xFF00` / Usage `0x0001`），65 字节定长报文 |
| FanControl | .NET 10 版与 .NET Framework 4.8 版均可（插件按 `netstandard2.0` 编译） |
| 产物 | `FanControl.GreatWallPsu.dll` |

### 换了个型号还能用吗

不确定的话按这个顺序确认，别直接设转速：

1. 电源上有没有那根 USB 线，设备管理器里能不能看到 `GreatWall HID Device`；
2. 用 `HidD_GetAttributes` 或设备属性确认 VID/PID 是 `04D8` / `003F`；
3. 只发读帧 `00 AA 7E 82 00 00 00`，看回应是不是 `00 AA 7E 81` 开头、字段数量级对不对（比如 Vin 应该在 200~240、+12V 在 11.5~12.5）。

三项都符合，说明协议大概率同源，可以试小步设转速（一次 ±200 rpm）；任一项不符就不要用。其它长城型号（包括无 USB 口的）**全部未经验证**。

## 功能

- 传感器：`电源风扇`（rpm，设备回报的实际运行转速）、`电源温度`（℃）
- 控制器：`电源风扇控制`，百分比 → 转速线性映射 `rpm = 550 + round(1650 × pct / 100)`，0% = 550 rpm，100% = 2200 rpm
- `Reset` 按钮 → 发模式命令 `0`，让电源回到固件自动曲线
- 轮询 400 ms 一次；设备掉线每 5 s 重连

## 安装

1. **完全退出 FanControl**（它是单实例、常驻托盘）。
2. 二选一：
   - 把 `FanControl.GreatWallPsu.dll` 丢进 FanControl 的 `Plugins` 目录；
   - 或把 Release 里的 `FanControl.GreatWallPsu.zip` 用 FanControl 界面里的「安装插件」装上。
3. 重新打开 FanControl → `Sensors` 页应出现一组 `长城电源 GW-EPS750SC`。

> **命名规则**：FanControl 的安装器只认 `FanControl.<名字>.dll` 这种文件名。
> 改名会报 `Wrong plugin format, expected FanControl.PluginName.dll in the zip archive`。
> 如果之前用别的名字部署过，先把旧 DLL 删掉，否则同一插件会被加载两次。

## 使用

1. `Sensors` 页：把 `电源风扇` 勾成 **Fan**（转速来源），`电源温度` 勾成 **Temp**。
2. `Controls` 页：新建控制项，来源选 `电源风扇控制`，然后跟一条以 `电源温度` 为输入的曲线，或直接拖百分比。
3. 想恢复电源自身的温控曲线：点这个控制项的 `Reset`。

## 两个必须知道的行为

**1. 转速是分步下发的。** 设备会**整条丢弃**跨度过大的设定：实测从 600 直接下发 2200，风扇纹丝不动、还掉回自动曲线。所以插件内部有一个独立的爬升线程，每 300 ms 把已下发值向目标推进 200 rpm，从最低到最高约 2~3 秒。

由此带来两个观感：卡片上的转速不会立刻变（这是设备的物理限制，不是插件卡了）；100% 时最终稳定在 **~2072 rpm**，因为风扇物理上限就在那，不是 2200。

**2. 手动设定只在句柄打开期间有效。** 关掉 FanControl，USB 句柄一释放，电源立刻回到自己的曲线。这是设备的固件行为，插件无法改变。

## 已知限制

- **不要和官方 `GWpowerSmartControl.exe` 同时运行**：两边会互相抢 HID 帧，读到的数据会互相串。
- 设定区间 550~2200，超出会被设备夹边（500 → 544，2250 → 2200）。
- 累计电量 kWh 只在内部读取，没有暴露成传感器；协议里清零计数的命令插件不会主动发。
- 电源自身的 70 ℃ 过温保护仍在固件里生效，插件不接管这层保护。
- 低负载时风扇会停转，此时 rpm = 0 是真实状态。

## 编译

需要 .NET SDK（或退回 .NET Framework 的 `csc.exe`，脚本会自动找）：

```powershell
pwsh -File build.ps1                 # 产出 FanControl.GreatWallPsu.dll
pwsh -File build.ps1 -Deploy -PluginsDir "C:\Program Files\FanControl\Plugins"
```

编译期只引用 FanControl 的 `FanControl.Plugins.dll`，它**不随仓库分发**。先把它复制到 `src/sdk/`：

```
src/
└─ sdk/
   └─ FanControl.Plugins.dll    ← 从你的 FanControl 安装目录复制过来
```

脚本会优先用 `src/sdk/`，找不到再试 `../../_fancontrol_sdk/app/`（原作者本地结构），都没有会直接报错提示。

## Python 参考实现（`gwpsu.py`）

仓库根目录的 `gwpsu.py` 是同一套协议的 Python 版，只用标准库 `ctypes`，不需要装任何依赖，Windows 上直接跑。想自己写脚本、或者想先在任何宿主之外验证设备通不通，用它最快。

```bash
python gwpsu.py                 # 打印一次完整状态
python gwpsu.py --json          # 同样的数据，JSON 输出，方便被别的程序吃掉
python gwpsu.py --watch 1       # 每秒刷新一次
python gwpsu.py --rpm 1200      # 设目标转速（一次性写入，跨太大设备会丢弃）
python gwpsu.py --mode eco      # 回自动曲线；--mode temp 切温控
```

作为库调用：

```python
from gwpsu import GreatWallPSU, find_device_path

print(find_device_path())        # 找不到设备时返回 None

with GreatWallPSU() as psu:      # 自动枚举 VID_04D8 / PID_003F 并打开
    st = psu.read_status()       # dict：vin iin pin rpm v5 v12 v5sb v33 vm12 temp kwh raw
    print(st['vin'], st['rpm'])
    psu.set_fan_rpm(1200)
    psu.set_mode('eco')
```

- 读失败返回 `None`，不会抛异常打断你的循环。
- 库只暴露 `eco` / `temp` 两种模式；**清零累计电量的命令没有入口**，也不打算加。
- 句柄关闭后手动设定自动失效，和 FanControl 插件的行为一致。

## 免责声明

- 本项目**非官方**，与长城电源无关；逆向仅用于互操作，未分发官方程序的任何代码或资源。
- 直接给电源风扇下发转速属于超出官方软件 UI 范围的操作。作者不对硬件损伤、数据丢失（含累计电量被清零）或保修失效负责。
- 用前请确认你的电源确实带 USB 监控口，并在只读模式下先确认数据合理。

## License

[MIT](LICENSE)。协议文档同样适用。

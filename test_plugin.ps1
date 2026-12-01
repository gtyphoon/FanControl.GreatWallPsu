param(
  [Parameter(Mandatory=$true)][string]$root,
  [Parameter(Mandatory=$true)][string]$sdk
)
# ASCII-only test harness for the plugin (run with Windows PowerShell 5.1)
$ErrorActionPreference = 'Stop'

[System.Reflection.Assembly]::LoadFrom((Join-Path $sdk 'FanControl.Plugins.dll')) | Out-Null
$asm = [System.Reflection.Assembly]::LoadFrom((Join-Path $root 'GreatWallPsuPlugin.dll'))
"loaded: " + $asm.FullName
$asm.GetTypes() | Where-Object { $_.IsPublic } | ForEach-Object { "  type: " + $_.FullName }

$code = @'
using System.Collections.Generic;
using FanControl.Plugins;
namespace TestHost {
  public class FakeContainer : IPluginSensorsContainer {
    public List<IPluginControlSensor> ControlSensors { get; set; }
    public List<IPluginSensor> FanSensors { get; set; }
    public List<IPluginSensor> TempSensors { get; set; }
    public FakeContainer() {
      ControlSensors = new List<IPluginControlSensor>();
      FanSensors = new List<IPluginSensor>();
      TempSensors = new List<IPluginSensor>();
    }
  }
  public class Logger : IPluginLogger { public void Log(string m) { System.Console.WriteLine("LOG " + m); } }
}
'@
$facade = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\Facades\netstandard.dll'
Add-Type -TypeDefinition $code -ReferencedAssemblies @((Join-Path $sdk 'FanControl.Plugins.dll'), $facade)

$logger = New-Object TestHost.Logger
$plugin = New-Object GreatWallPsu.GreatWallPsuPlugin -ArgumentList $logger
"plugin name: " + $plugin.Name
$plugin.Initialize()
$c = New-Object TestHost.FakeContainer
$plugin.Load($c)

"controls: " + $c.ControlSensors.Count + "  fans: " + $c.FanSensors.Count + "  temps: " + $c.TempSensors.Count
foreach ($s in $c.FanSensors)  { "  fan  " + $s.Id + " | " + $s.Name }
foreach ($s in $c.TempSensors) { "  temp " + $s.Id + " | " + $s.Name }
foreach ($s in $c.ControlSensors) { "  ctrl " + $s.Id + " | " + $s.Name }

for ($i = 0; $i -lt 4; $i++) {
  Start-Sleep -Milliseconds 700
  $plugin.Update()
  "poll ${i}: rpm=" + $c.FanSensors[0].Value + " temp=" + $c.TempSensors[0].Value + " ctrlVal=" + $c.ControlSensors[0].Value
}

"--- set 20 percent (expect ~800 rpm) ---"
$c.ControlSensors[0].Set([single]20)
for ($i = 0; $i -lt 6; $i++) {
  Start-Sleep -Milliseconds 1000
  $plugin.Update()
  "  after set rpm=" + $c.FanSensors[0].Value
}

"--- set 60 percent (expect ~1400 rpm) ---"
$c.ControlSensors[0].Set([single]60)
for ($i = 0; $i -lt 6; $i++) {
  Start-Sleep -Milliseconds 1000
  $plugin.Update()
  "  after set rpm=" + $c.FanSensors[0].Value
}

"--- reset (back to ECO auto) ---"
$c.ControlSensors[0].Reset()
for ($i = 0; $i -lt 6; $i++) {
  Start-Sleep -Milliseconds 1000
  $plugin.Update()
  "  after reset rpm=" + $c.FanSensors[0].Value
}

$plugin.Close()
"done"

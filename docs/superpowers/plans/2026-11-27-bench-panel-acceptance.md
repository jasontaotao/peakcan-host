# Bench Panel 手动验收记录（spec §13）

> 本清单必须由真机操作者在带真实 PEAK 硬件与 ECU 的台架上逐项执行；未实际跑过的项不得填写「通过」，本文件默认全部留空。

准备（放 `tests/PeakCan.Host.Core.Tests/TestData/Dbc/`）：
- `bench-panel-demo.dbc`：在现有 `byte-layout-demo.dbc` 基础上补一个 1-bit 信号（ContactorCtrl）和一个带 `VAL_` 表的非 muxor 状态信号（ChargeState）。
- `bench-panel-fd-demo.dbc`：一条 `Dlc = 12` 的 FD 报文（验证 §9.3 与 FD 帧构造）。

## 验收步骤

1. 加载 DBC → 添加 SOC（控制）、ContactorCtrl（控制）、ChargeState（控制）、FaultFlags（控制）、PackVoltage（监视）；再试选 Mode（muxor）→ 被拒绝并提示由组头控制。
   - 判定：SOC Slider、ContactorCtrl Toggle、ChargeState Enum、FaultFlags Numeric、PackVoltage 监视。
   - 五张卡默认未武装；初值取反馈或下限。
   - 结果：

2. 武装 SOC，记下 ECU 当前帧；点「发送一次」→ trace 出现 BMS_Status；用 byte layout 对照，未武装信号的位与 ECU 帧一致（不是 0）。
   - 结果：

3. 在还没收到 BMS_CellVolt 帧时，只武装其中一张卡 → 该组报「缺少基线帧」、不发；收到 ECU 帧后再发 → 其余信号与 ECU 帧一致，不静默发 0。
   - 结果：

4. 点「启动」→ 出现确认清单（报文名/ID/周期/武装卡数）→ 确认后周期运行。
   - 结果：

5. 切 BMS_CellVolt 组头分支 → 新分支卡反馈 `—`；武装新分支信号后可发。
   - 结果：

6. 停发 BMS_CellVolt 组 → 该组不再发，监视卡仍刷新；恢复后重新进入发送集。
   - 结果：

7. 断开通道 → 连续 3 拍失败 → 停表 + 红字；重新连接不自动重启。
   - 结果：

8. 关面板窗 → 停表；重新开窗 → 停止态、卡片与值保留、全部未武装。
   - 结果：

9. 重启 app → 布局/顺序/周期值/组停发/折叠恢复；全部未武装、周期停止。
   - 结果：

10. 重载一个删掉 SOC 的 DBC → SOC 卡灰显「DBC 中已不存在」、不发送不删除；换回原 DBC → 自动恢复。
    - 结果：

11. 断开 ECU、只开周期 → 反馈必须变灰且**不跟随自己发出的值**（验证 PEAK 不回显）。
    - 结果：

12. FD：加载 `bench-panel-fd-demo.dbc`，发一帧 12 字节报文；trace 的载荷长度显示 12 字节（对应 DLC 码 9，不是 24 字节），验证 §9.3。
    - 结果：

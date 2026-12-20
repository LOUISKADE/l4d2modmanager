# 第三轮：补齐外部审查挂着的两项 M0 必须项

**日期**　2026-11-25
**来源**　前两轮审查（`review-round1.md`、`review-round2.md`）里被列为「M0 必须但我没做」的两项
**结果**　两项都已实现并用真实数据验证

---

## 一、`Workshop_log.txt` 观测点（D 实验更早的信号）

### 为什么重要

第一轮审查就指出：只看 `addons/workshop` 目录，遇到「Steam 在游戏关闭时也下完」的情况就分不清
是管理器的作用还是 Steam 原生行为；而 `Steam\logs\workshop_log.txt` 是 Valve 定义的工坊传输与安装日志，
**比 VPK 落盘更早暴露目标**。

### 本机的真实日志（1890 KB，2026-11-25 01:54 仍在写）

```
[2026-11-24 17:38:51] [AppID 550] Loaded workshop items in "C:\Program Files (x86)\Steam\steamapps\workshop" (0 installed, 0 needed)
[2026-11-24 17:39:21] [AppID 550] Requesting updated subscription list
[2026-11-24 17:39:22] [AppID 550] Subscribed items did not change. Number of items: 90 (cache update time: 1795513161)
[2026-11-24 22:54:03] [AppID 550] Subscribed items changed. Number of items: 91 (update time: 1795532043)
[2026-11-24 23:38:54] [AppID 550] Subscribed items did not change. Number of items: 91 (cache update time: 1795534734)
```

**这直接证明了 D 的可行边界**：
- Steam **确实会在游戏关闭时周期性拉取 AppID 550 的订阅列表**（46 次 `Requesting`、43 次 `unchanged`）；
- 订阅条目**变化**时日志会写 `Subscribed items changed.` 并给出新的条目总数；
- 本机历史上真有 3 次变化被记录下来。

### 实现

`WorkshopLogReader`（Infrastructure/Steam）：

| 能力 | 说明 |
| --- | --- |
| 解析 5 类事件 | `request` / `changed` / `unchanged` / `loaded` / `skipped`，其余降级为 `other` 并保留原文 |
| 按 AppID 过滤 | 默认 550；日志里混着 730、241100、985 等 |
| 只读尾部 | `maxLines` 用 64 KB 分块从文件尾回读，避免把几十 MB 日志全读进内存 |
| 时间过滤 | `since` |
| 从不抛 | 文件不存在、被占用、编码异常都降级为 `Problem` |

新命令：

```powershell
probe logfeed --game-root "<安装根>"            # 默认 AppID 550
probe logfeed --log "<workshop_log.txt>" --tail 200 --json
```

### 实测输出

```
日志           : c:\program files (x86)\steam\logs\workshop_log.txt
大小 / 最后写  : 1890.2 KB / 2026-11-24 17:54:04 UTC
AppID          : 550（事件 159 条）
  request    46
  unchanged  43
  loaded     34
  skipped    33
  changed    3

最后观测条目数 : 91
最后一次变化   : 2026-11-24 22:54:03 → 91 项

订阅变化时间线（这是 D 实验要的第一手证据）:
  2026-11-06 02:21:24  条目数 91  (行 13750)
  2026-11-18 08:45:13  条目数 90  (行 16282)
  2026-11-24 22:54:03  条目数 91  (行 17290)
```

### 对 D 实验判据的修正

原来的判据是「`addons/workshop` 出现新 vpk + `addonlist.txt` 自动追加」。
按第一轮审查意见，`addonlist.txt` 是否追加**不再作为必要条件**。现在的证据链分四层：

| 层 | 观测点 | 现状 |
| --- | --- | --- |
| L0 订阅动作 | 玩家点击订阅（时间记录） | 待真实动作 |
| **L1 订阅列表变化** | **`workshop_log.txt` 的 `Subscribed items changed.`** | **已可读，本机有 3 次历史实证** |
| L2 传输活动 | `workshop_log.txt` 的下载/安装行、`content_log.txt` | 解析器已支持 `loaded`，下载行未单独建模 |
| L3 文件落盘 | `addons/workshop/*.vpk`（`probe watch`） | 已验证 |
| L4 游戏登记 | `addonlist.txt` 是否被追加 | 待真实动作；**不再是必要条件** |

这比只看 L3/L4 强得多：**即使 Steam 在游戏关闭时自己下完，L1 仍会留下「订阅列表变了」的记录**，
可以据此区分「Steam 原生行为」与「管理器的额外贡献」。

---

## 二、单写入者（跨进程写锁）

### 规则（对应第一轮第 ③ 条「必须现在明确谁能写」）

- 同一时刻只有一个进程持有写锁，持有者才能 `Upsert` / `Remove` / 迁移 schema。
- 拿不到锁的进程**降级为只读**：可以查询、可以显示，但迁移、刷新、写状态全部拒绝。
- 锁是操作系统级独占句柄，进程崩溃由系统释放，不留死锁。
- 锁文件与信息文件分离：`*.writer.lock` 承担互斥（`FileShare.None`），
  `*.writer.owner` 存持有者描述（可被其他进程读到），这样报错能直接说出是谁占着。

### 实测（跨进程，不是单元测试）

```
1. 正常索引             → 32 ms，91 项
2. PowerShell 抢占锁文件 → index 被拒，EXIT=5
   持有者：FAKE-OTHER-PROCESS|pid=99999|manual-test
3. 释放后               → 35 ms，恢复正常
```

### 桌面端的处理

`MainWindow` 拿不到锁时不再抛「失败」，而是：
- 从库里读已有安装的最后一次索引结果并显示；
- 状态栏写明「只读模式：另一个进程正在写索引库（持有者信息），本次不做索引」。

---

## 三、测试

```
总计 81，失败 0，成功 81
```

本轮新增 19 个：

| 文件 | 数量 | 覆盖 |
| --- | --- | --- |
| `WorkshopLogReaderTests` | 12 | 5 类真实句式、时间戳/update time、loaded 路径与计数、别的 AppID 与畸形行、变化时间线、tail 只读尾部、缺文件、since 过滤 |
| `WriteLockTests` | 4 | 第二个实例降级只读且写入明确抛异常、`requireWriteAccess` 直接抛、持有者信息可读、只读不触发迁移 |

---

## 四、本轮修掉的两个自身缺陷

| 问题 | 现象 | 处理 |
| --- | --- | --- |
| `Dispose()` 没释放写锁 | 28 个测试挂在「锁文件被占用」删不掉临时目录 | 替换脚本的条件被构造函数里已有的 `_writeLock.Dispose()` 挡住，实际没插进去；补上并改为两个文件分离 |
| 锁文件独占导致读不到持有者 | 报错只能说「无法读取持有者信息」 | 拆成 lock + owner 两个文件 |

---

## 五、仍未完成

按两轮审查的清单，剩下这些：

1. **D/P/R 真机** —— 三条通道依然未实测。L1 观测点已就绪，等一次真实订阅动作即可出结论。
2. `content_log.txt` 的下载行未单独建模（`workshop_log.txt` 的 `loaded` 已支持）。
3. 正文级 SHA-256（审查认为可后置）。
4. 单消费者写入队列（审查认为可后置；写锁已解决「谁能写」，但没解决「谁先写」）。
5. 摘要字段覆盖不全（缺 archiveIndex / 偏移 / preload）。
6. `addonlist.txt` 的写回与三方合并（T05）。

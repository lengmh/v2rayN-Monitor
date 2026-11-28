# 可选 sing-box 统计扩展

## 1.14.6 独立候选（不部署）

候选版本为 `1.14.6-monitor-test.1`，固定上游 sing-box
`a713aee3058f97f3facc98e85244a3e73c82dca1`，使用 Go 1.26.8、
Windows amd64、CGO=0、上游 Windows 标签与 `with_v2ray_api`。
正式发布的 `1.14.1-monitor-test.5` 复现资料见
[v0.2.1 对应源码](https://github.com/lengmh/v2rayN-Monitor/tree/v0.2.1/extensions/sing-box)。

按序应用原有四层统计补丁和一层只含合成测试的补丁。
1.14.6 的路由器先解析策略组到实际叶出站，再把同一个对象用于当前连接。
成员计数绑定该路由选定的实际对象，并保留原路由组计数。不要按请求结束时的组选择
重算已建立连接的归属。URLTest 探测仍使用独立计数。

在 Windows 上运行：

```powershell
./extensions/sing-box/build-ci.ps1 -OutputRoot (Join-Path $env:TEMP 'monitor-singbox-1146')
```

需要 Git、tar 和固定版本 Go。脚本核对固定源码归档、依赖清单、回归结果与二进制版本；
可通过 `-SourceArchive` 提供已下载归档。补丁、完整上游源码、许可、EXE 和构建记录
保存在输出的 `artifacts` 内。回环集成测试覆盖嵌套 selector 切换、新旧连接归属、
真实 gRPC 出站/成员计数及启动 URLTest 的计数隔离。

本分支不修改正式组件下载配置、允许列表、Xray 或现有安装；候选不能作为正式包使用。
真实 v2rayN 客户端联合验证及摘要固定须独立完成。

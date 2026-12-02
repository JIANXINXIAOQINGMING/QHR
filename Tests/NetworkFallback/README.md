# 超时与本地回退回归检查

在 Windows 上运行：

```powershell
dotnet run --project Tests/NetworkFallback/NetworkFallback.csproj
```

测试项目直接链接生产服务代码，使用模拟 HTTP 响应和真实的 `HttpClient.Timeout`，不访问外部服务。生成的测试考勤使用 Windows DPAPI 加密，保存在测试输出目录内的独立临时文件夹，测试完成后清理；不会读取或修改真实账号的记录。

覆盖节假日备用源、全部数据源超时后的缓存/无缓存回退、离线不联网、主动取消、下一年度请求取消、QHR 无缓存中文提示以及审批超时后保留最新打卡和本地扣减数据。

另有历史扣减审批测试：通过模拟 QHR 详情给旧档案补齐开始、结束和跨午夜时段，检查加密保存后离线读取仍一致。独立的计算规则测试可运行 `dotnet run --project Tests/OvertimeRules`。

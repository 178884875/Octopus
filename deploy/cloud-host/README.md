# Octopus Cloud Host (P0 验证指南)

本镜像在容器内以 Avalonia Headless 模式运行 `octopus-host`（[src/Octopus.Host](../../src/Octopus.Host)），自动向 `Octopus-Server` 完成一次性设备登记并保持中转长连接。

## 环境变量

| 变量 | 必填 | 默认值 | 说明 |
|---|---|---|---|
| `OCTOPUS_RELAY_URL` | 是 | — | 中转服务地址（例如 `http://host.docker.internal:5080` 或 `https://octoterm.si`） |
| `OCTOPUS_ENROLL_TOKEN` | 首次必填 | — | `POST /v1/internal/cloud/enroll-tokens` 或开发模式 `POST /v1/cloud/enroll-token` 签发的一次性令牌 |
| `OCTOPUS_DEVICE_NAME` | 否 | 容器主机名 | 设备列表中显示的名称 |
| `OCTOPUS_DATA_DIR` | 否 | `/home/octo/.octopus` | 持久化数据目录（放于持久卷下） |
| `OCTOPUS_CLOUD_TRUST_ACCOUNT` | 否 | `true` | 默认信任同账号下的全部设备 |
| `OCTOPUS_ACCESS_PASSWORD` | 否 | 随机生成 | 可选自定义 8 位访问密码 |
| `OCTOPUS_CLOUD_PRINT_PASSWORD` | 否 | `false` | 设为 `1` 在启动日志打印访问密码，便于调试 |

## 本地 P0 联调步骤

1. **启动 `Octopus-Server`（开发模式）**

```bash
cd /Users/token/code/Octopus/Octopus-Server
dotnet run --project src/Octopus.Server.Api -- --dev
```

2. **用桌面端账号的访问令牌签发一次性登记令牌**（或使用 `Cloud__InternalToken` 调 `/v1/internal/cloud/enroll-tokens`）：

```bash
curl -sS -X POST http://localhost:5080/v1/cloud/enroll-token \
  -H "Authorization: Bearer <YOUR_ACCESS_TOKEN>" \
  -H "Content-Type: application/json" \
  -d '{"deviceName":"Octopus Cloud P0"}'
```

3. **构建并运行云主机镜像**（也可通过 `OpenSandbox.Server` 的 `POST /v1/sandboxes` 启动）：

```bash
docker build -f deploy/cloud-host/Dockerfile -t octopus-cloud-host:dev .

docker run --rm -it \
  -e OCTOPUS_RELAY_URL=http://host.docker.internal:5080 \
  -e OCTOPUS_ENROLL_TOKEN=<ENROLL_TOKEN> \
  -e OCTOPUS_DEVICE_NAME="Octopus Cloud P0" \
  -e OCTOPUS_CLOUD_PRINT_PASSWORD=1 \
  -v octopus-cloud-p0-home:/home/octo \
  octopus-cloud-host:dev
```

4. **打开桌面端 Octopus**：在账号设备列表里即可看到在线的 `Octopus Cloud P0`（`kind=cloud`），直接连接打开终端或运行 `claude` / `codex`。

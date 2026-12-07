# FileSharing 前端 API v1

管理 API 使用 HTTPS 同源访问，路径前缀为 `/api/v1`。下文用 `D` 表示设备 UUID，`R` 表示服务器根授权 UUID。JSON 属性采用 camelCase。数字序列游标用十进制字符串，避免前端精度损失。日期除特别说明外为 ISO 8601。可用的 OpenAPI 文档由服务端在 `/openapi/v1.json` 生成，生产环境访问需要已解锁会话。可执行请求示例见 [FileSharing.http](../FileSharing.http)。

## Passkey 与锁定状态

| 方法与路径 | 请求 | 成功响应 |
| --- | --- | --- |
| `GET /auth/status` | 无 | `200 {initialized,unlocked,session}` |
| `POST /auth/passkeys/registration/options` | `{secret}` | `200 {challengeId,publicKey}` |
| `POST /auth/passkeys/registration` | `{secret,challengeId,credential}` | `204` |
| `POST /auth/passkeys/authentication/options` | 空 | `200 {challengeId,publicKey}` |
| `POST /auth/passkeys/authentication` | `{challengeId,credential}` | `200 {id,createdAt,expiresAt}` 与 Set-Cookie |
| `POST /auth/passkeys/recovery/options` | `{secret}` | `200 {challengeId,publicKey}` |
| `POST /auth/passkeys/recovery` | `{secret,challengeId,credential}` | `204` 并撤销全部管理会话 |
| `POST /auth/lock` | 空 | `204` 并清除当前会话 |

首次访问时先读取状态。`initialized:false` 时由管理员提供部署 `.env` 中的随机密钥。密钥只在注册或恢复流程的两个 POST 请求体中发送。前端可以通过以下逻辑提交浏览器原生凭证。注册及恢复完成后执行验证流程解锁。浏览器须支持 WebAuthn 和 JSON 转换接口。

```javascript
async function apiPost(path, body) {
    const response = await fetch("/api/v1" + path, {
        method: "POST",
        credentials: "same-origin",
        headers: body === undefined ? undefined : { "Content-Type": "application/json" },
        body: body === undefined ? undefined : JSON.stringify(body)
    })
    if (!response.ok) throw await response.json()
    return response.status === 204 ? undefined : response.json()
}

async function setupPasskey(secret, recovery = false) {
    const path = "/auth/passkeys/" + (recovery ? "recovery" : "registration")
    const { challengeId, publicKey } = await apiPost(path + "/options", { secret })
    const credential = await navigator.credentials.create({
        publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(publicKey)
    })
    return apiPost(path, { secret, challengeId, credential: credential.toJSON() })
}

async function unlock() {
    const path = "/auth/passkeys/authentication"
    const { challengeId, publicKey } = await apiPost(path + "/options")
    const credential = await navigator.credentials.get({
        publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(publicKey)
    })
    return apiPost(path, { challengeId, credential: credential.toJSON() })
}
```

每个 challenge 只有一次提交机会，2 分钟内有效。生产 Cookie 为 `__Host-fs-admin`，浏览器自动保存并发送。修改请求和 WebSocket 握手须携带精确同源的 `Origin`。HTTP 客户端测试时显式添加此头。上锁后所有管理调用返回 `401`，FTP 账号继续按各自授权工作。

```json
{"initialized":true,"unlocked":false,"session":null}
```

## 通用响应

列表 `limit` 默认为 50，范围 1–200。按游标分页的列表使用上一页的 `nextCursor`，最后一页为 `null`。事件历史使用 `after` 和以下示例中的 `cursor`。目录分页使用单独的偏移量及快照修订号。

```json
{"items":[{"id":"144bae60-503d-45e3-8a17-ec7a64886c20","name":"Design Mac"}],"nextCursor":null}
```

```json
{"items":[{"sequence":"1203","deviceId":"144bae60-503d-45e3-8a17-ec7a64886c20","topic":"cpu","time":"2026-11-19T08:22:00Z","payload":{"usagePercent":12.1}}],"cursor":"1203","hasMore":false}
```

错误使用 `application/problem+json`，由 `status` 与 `code` 分流。框架级方法拒绝、模型绑定和请求大小限制也可能只提供标准 Problem Details 的 `title`。

```json
{"title":"snapshot_changed","status":409,"code":"snapshot_changed","traceId":"0HN6B4M91Q846:0000002A"}
```

| HTTP | 常见错误码 |
| --- | --- |
| 400 | `invalid_request`、`invalid_path`、`invalid_sort`、`invalid_directory_page`、`invalid_cursor`、`invalid_time_range`、`unsupported_permission`、`invalid_diagnostic_command` |
| 401 | `authentication_required`，含会话锁定、WebAuthn 失败、challenge 已消费或密钥错误 |
| 403 | `invalid_origin`、`invalid_host`、`root_access_denied`、`agent_connection_access_required`、`permission_denied`、`filesystem_access_denied` |
| 404 | `not_found`、`device_not_found`、`ftp_account_not_found`、`snapshot_unavailable`、`transfer_not_found` |
| 409 | `revision_conflict`、`device_already_connected`、`agent_connection_changed`、`device_capacity`、`passkey_already_configured`、`passkey_configuration_changed`、`snapshot_changed`、`already_exists`、`directory_not_empty`、`cross_volume`、`delete_incomplete`、`root_identity_changed` |
| 410 | `resync_required`、`archive_expired`、`agent_connection_ended` |
| 412 | `version_mismatch`，重新获取条目版本 |
| 413 | `too_large`、`invalid_chunk_length`、`archive_size_limit`、`archive_entry_limit` |
| 416 | `range_not_satisfiable`，响应含 `Content-Range: bytes */<length>` |
| 422 | `unsupported` |
| 428 | `file_version_required` |
| 429 | `device_busy`、`limit_reached`、`archive_limit`、`stream_limit`、`watch_limit`、`job_limit` 或请求频率限制 |
| 503 | `device_unavailable`、`device_timeout` 或设备操作失败 |

## 公网自动接入、设备与策略

| 方法与路径 | 参数 / 请求体 | 响应 |
| --- | --- | --- |
| `GET /devices` | `cursor,limit,search,includeRevoked` | `200 Page<Device>` |
| `GET /devices/D` | 无 | `200 Device` |
| `PUT /devices/D` | `{name,profileId,revision}` | `200 Device` |
| `DELETE /devices/D` | 无 | `204` 注销 UUID 并释放名额 |
| `PUT /devices/D/connection-access` | `{connectionId,enabled}` | `200 Device.connection`，控制当前连接的远程操作 |
| `GET /devices/D/policy` | 无 | `200 {deviceId,revision,inherited,settings}` |
| `PUT /devices/D/policy` | `{revision,settings}`，`settings:null` 恢复继承 | `200 DevicePolicy` |
| `GET /collection-profiles` | `cursor,limit` | `200 Page<Profile>` |
| `POST /collection-profiles` | `{name,settings}` | `201 Profile` |
| `GET /collection-profiles/{id}` | UUID 或 `default` | `200 Profile` |
| `PUT /collection-profiles/{id}` | `{name,settings,revision}` | `200 Profile` |
| `DELETE /collection-profiles/{id}` | 无 | `204` 移除未被设备使用的自定义配置 |

```json
{"id":"144bae60-503d-45e3-8a17-ec7a64886c20","name":"Design Mac","profileId":"default","createdAt":"2026-11-19T08:21:00Z","revokedAt":null,"revision":1,"connection":{"online":true,"protocol":"wss","connectedAt":"2026-11-19T08:21:05Z","lastCommunicationAt":"2026-11-19T08:22:00Z","latencyMs":8.2,"connectionSeconds":55,"connectionId":"2191fa7c-cebe-40ad-baea-56b42a4276dc","accessGranted":false,"peerAddress":"203.0.113.15"}}
```

设备可以在公网自动登记和上线。管理端可以用 `connectionId` 识别当前连接，用 `accessGranted` 控制文件浏览及远程操作按钮。管理员确认当前连接后提交 `{connectionId,enabled:true}`，提交 `enabled:false` 则结束当前连接的远程操作授权。重连使用同一设备 UUID，并自动产生新的 `connectionId`。过期的连接 ID 返回 `agent_connection_changed`。Agent 握手及 HTTPS 长轮询见 [架构协议](architecture.md#通信协议)。

Profile 为 `{id,name,settings,revision}`。采样周期以秒为单位，`0` 表示由手动刷新或系统事件触发。KeepAwake 是配置状态，生效状态位于设备的 `power` 样本。

```json
{"cpu":0,"memory":0,"disk":60,"battery":60,"displays":0,"network":30,"system":60,"agent":60,"power":60,"storage":60,"appsRunning":60,"keepAwake":true}
```

## 首次启动权限策略

| 方法与路径 | 请求 | 成功响应 |
| --- | --- | --- |
| `GET /agent/v1/config`（完整路径） | 无 | `200 {requestPermissionsOnFirstLaunch}` |
| `GET /api/v1/config` | 无 | `200 {requestPermissionsOnFirstLaunch,revision}` |
| `PUT /api/v1/config` | `{requestPermissionsOnFirstLaunch,revision}` | `200 {requestPermissionsOnFirstLaunch,revision}` |

默认开启。读取 Agent 策略无需会话，响应仅含策略布尔值，且禁止缓存。管理接口要求已解锁的 Passkey 会话，写入使用当前 `revision`，版本冲突返回 `409 config_revision_conflict`。实际变更计入审计。

新安装的 Agent 启动时请求配置。服务端暂不可达时，Agent 继续连接流程，并定期重试配置。开启时依次申请 Downloads、Documents、Desktop、macOS 15.4 起支持的剪切板授权，以及本地通知。剪切板申请只访问类型信息以触发系统提示。输入监控由用户在 macOS 系统设置中单独管理。每次新安装只执行一轮，用户在本机处理系统提示。已安装的 Agent 及已处理策略的安装不会因切换开关重复弹窗。

## Agent 维护模式

`GET/POST /devices/D/maintenance` 读取或开启单台 Mac 的十分钟维护租约，`DELETE /devices/D/maintenance/{leaseId}` 提前结束它。开启需要已授权的当前连接和 Agent 的本地确认。结束支持 Agent 已停机的情况。状态、更新流程及 `maintenance.changed` 订阅见 [维护模式](maintenance-mode.md)。

## 根与权限

| 方法与路径 | 参数 / 请求体 | 响应 |
| --- | --- | --- |
| `GET /devices/D/file-roots/local` | 无 | `200 [{rootKey,label,writable,primary}]` Mac 声明 |
| `GET /devices/D/file-roots` | `cursor,limit` | `200 Page<Root>` 当前服务器授权 |
| `POST /devices/D/file-roots` | `{rootKey,label,writable,enabled}` | `201 Root` |
| `GET /devices/D/file-roots/R` | 无 | `200 Root` |
| `PUT /devices/D/file-roots/R` | `{rootKey,label,writable,enabled,revision}` | `200 Root` |
| `DELETE /devices/D/file-roots/R` | 无 | `204`，相关 FTP 授权一并失效 |
| `GET /devices/D/permissions` | 无 | `200 Snapshot`，`value` 以五个权限名为键 |
| `POST /devices/D/permissions/requests` | `{kind}` | `202 Job`，用同一端点重试 |

Root 为 `{id,deviceId,rootKey,label,writable,enabled,revision}`。TCC 管理包含 `downloads`、`documents`、`desktop`、`inputMonitoring`、`pasteboard`。目录读写以服务器 Root、终端本地范围和 macOS 权限的交集为准。系统结果包括 `notDetermined`、`allowed`、`denied`、`requiresSystemSettings`、`unavailable` 或 `unknown`。phase 为 `idle`、`requesting`、`completed`。在权限作业完成前向用户展示 macOS 设备本机操作提示。

`filesystem_access_denied` 表示 macOS 拒绝相应文件操作。`root_identity_changed` 表示本地共享根的卷 UUID 或目录 inode 校验失败，需要在 Mac 上确认路径并重新批准该根。Agent 会自动升级路径和 inode 仍匹配、仍归当前用户所有的旧 HOME 记录，保留原根标识及服务器授权。其他旧记录在装载编号一致时自动取得卷 UUID。已经换号、无法确认卷身份的旧外置共享根需要在 Mac 上重新选定。

剪贴板请求返回系统报告的应用级设置。`requiresSystemSettings` 对应「每次询问」，单次系统许可后也可能保持这个状态。`allowed` 对应「始终允许」，`denied` 对应「始终拒绝」，`notDetermined` 表示系统尚未建立应用权限条目。剪贴板权限探测回报中只有权限状态和时间。 [Apple 剪贴板权限说明](https://developer.apple.com/documentation/appkit/nspasteboard/accessbehavior-swift.enum)

```json
{"topic":"permissions","observedAt":"2026-11-19T08:22:00Z","stale":false,"value":{"documents":{"state":"allowed","phase":"completed","writable":true,"checkedAt":"2026-11-19T08:22:00Z","systemSettingsPane":"Privacy_FilesAndFolders"}}}
```

Agent 0.5.4 起，自动 HOME 共享对本机用户可写的普通路径开放新建、上传、改名和移动。服务端会升级仍可识别且未经手动修改的旧默认授权，并保留原根 ID。macOS 会检查实际操作权限。移动会检查源路径及目标路径。HOME 中的 `Library` 与 `Applications` 按只读处理。

`downloads`、`documents` 和 `desktop` 的权限申请继续返回目录写入检测结果。旧版结果可能省略 `writable`。对仍使用旧 HOME 写入规则的部署，默认共享中的这三类目录在 `phase:"completed"`、`state:"allowed"`、`writable:true` 后可写。

## 文件与目录

文件参数 `path` 使用原始名称以 `/` 连接，作为查询参数时做 URL 编码。共享根用空路径。`rootId` 必须使用服务器根授权 ID。名字内带有空格、扩展名和 Unicode 均可按原样提交。

| 方法与路径 | 参数 / 请求体 | 响应 |
| --- | --- | --- |
| `GET /devices/D/files/entries` | `rootId,path?,hidden?,sort?,direction?,offset?,limit?,revision?` | `200 DirectoryPage` |
| `GET /devices/D/files/entry` | `rootId,path?,summary?`，目录默认返回聚合 | `200 FileEntry` |
| `GET /devices/D/files/thumbnail` | `rootId,path,version`，可为空路径 | `200 image/png` |
| `POST /devices/D/files/directories` | `{rootId,path}` | `201 FileEntry` |
| `POST /devices/D/files/renames` | `{rootId,path,newName,version}` | `200 FileEntry` |
| `POST /devices/D/files/moves` | `{rootId,path,destination,version,destinationRootId?}`，跨授权根要求同设备同卷 | `200 FileEntry` |
| `POST /devices/D/files/trash` | `{rootId,path,version}` | `200 {path,trashName}` |
| `DELETE /devices/D/files/entry` | `rootId,path,version,recursive?` | `204` 永久删除 |

`hidden=true` 显示允许访问的隐藏项。排序键为 `name`、`size`、`createdAt`、`addedAt`、`modifiedAt`、`type`、`lastOpenedAt`。默认名称升序，方向用 `asc` 或 `desc`。目录的列表 size 值为 0，递归大小见 `folder.folderSize`。目录页依次传入 `nextOffset` 和上一页的 `revision`，保持过滤与排序条件。收到 `snapshot_changed` 后从第 1 页重取。前端用 `snapshotRevision` 对照 WS 的 `previousRevision`，两个 revision 的用途不同。

```json
{"revision":"page-revision","snapshotRevision":"directory-snapshot","total":1,"items":[{"name":"plan.pdf","path":"project/plan.pdf","fullPath":"/Users/managed/project/plan.pdf","kind":"file","size":2048,"createdAt":"2026-11-19T08:21:00Z","addedAt":"2026-11-19T08:21:30Z","modifiedAt":"2026-11-19T08:22:00Z","lastOpenedAt":null,"lastAccessedAt":"2026-11-19T08:22:00Z","fileType":"com.adobe.pdf","extension":"pdf","owner":501,"mode":420,"version":"entry-version","hidden":false,"thumbnail":"pdf","folder":null}],"nextOffset":null}
```

`addedAt` 是 macOS 文件系统记录的项目加入当前目录的时间。旧版 Agent、不支持该属性的卷和无法确定单一目录加入时间的硬链接会返回 `null`。按该字段升序时缺失值在前，降序时在后。同值按名称升序排列。 [Apple Date Added 属性](https://developer.apple.com/documentation/foundation/urlresourcekey/addedtodirectorydatekey)

`mode` 是 POSIX 数字权限，上例 420 即 `0644`。lastOpenedAt 使用 Spotlight 的 LastUsedDate，未索引时为 `null`。缩略图值为 `image`、`pdf`、`file`、`folder` 或 `null`。前端按需加载 PNG。图片和 PDF 以有界尺寸取预览，其余取类型图标。目录的聚合形如 `{folderSize:7248,filesCount:5,foldersCount:2,complete:true}`。聚合跳过受保护目录，达到扫描限制或遇到权限不足时可返回 `complete:false`。废纸篓适用于与用户 HOME 同卷且 Finder 废纸篓可访问的项目。永久删除非空目录需要 `recursive=true`，并检查条目版本和范围。

## 文件传输与 ZIP

| 方法与路径 | 参数 / 请求体 | 响应 |
| --- | --- | --- |
| `POST /transfers` | `Idempotency-Key`，`{deviceId,rootId,kind,path?,version?,length?,entries?}` | `201 Transfer`，同请求重试 `200` |
| `GET /transfers` | `cursor,limit,deviceId,state` | `200 Page<Transfer>` |
| `GET /transfers/{id}` | 无 | `200 Transfer` |
| `DELETE /transfers/{id}` | 无 | `204`，取消待传输的作业 |
| `GET /transfers/{id}/content` | 可选 `Range,If-Range` | `200` 或 `206` 文件或 ZIP |
| `HEAD /transfers/{id}/content` | 可选 `Range,If-Range` | 同 GET 的元数据头 |
| `PUT /transfers/{id}/content` | `Upload-Offset`，单块 binary，1 至 262144 字节 | `204`，响应头 `Upload-Offset` |
| `POST /transfers/{id}/commit` | 空 | `200 FileEntry` |

`kind` 取 `download`、`archive` 或 `upload`。单文件下载提供 `path`，待客户端重试时保留原先 ETag 并请求 `Range: bytes=<next>-`。源文件替换时返回 `412`。归档在同设备同根选择 `entries` 中的文件或文件夹，最多 100 项。可用 `path` 指定一个目录，空路径表示整个已授权根。ZIP 作业由 `preparing` 变为 `ready` 后返回 `downloadUrl`。准备期间 `offset` 表示已整理的源字节数，成品发布时重置。下载上传进度是已登记的连续偏移。上传指定 `length`，覆盖现有文件时携带目的文件版本，传满后 commit。每个文件/归档上限 64 GiB。下载链接受会话与根授权控制。

```json
{"id":"2204ec63-266b-45d3-8f67-8a088c744b21","deviceId":"144bae60-503d-45e3-8a17-ec7a64886c20","rootId":"84a38c77-f769-4e27-b6d0-331281675ebd","kind":"archive","state":"ready","path":"","fileName":"files.zip","version":"2204ec63-266b-45d3-8f67-8a088c744b21","length":34181,"offset":0,"createdAt":"2026-11-19T08:22:00Z","updatedAt":"2026-11-19T08:22:02Z","error":null,"downloadUrl":"/api/v1/transfers/2204ec63-266b-45d3-8f67-8a088c744b21/content"}
```

## FTP、FTPS 和 SFTP

| 方法与路径 | 参数 / 请求体 | 响应 |
| --- | --- | --- |
| `GET /ftp/connection` | 无 | `200 [{mode,host,port,scheme,address,hostKeyFingerprint?,available?}]` |
| `GET /ftp/connections` | 可选 `accountId` | `200 [{id,accountId,protocol,peerAddress,connectedAt,lastActivityAt}]` |
| `GET /ftp/accounts` | `cursor,limit` | `200 Page<FtpAccount>` |
| `POST /ftp/accounts` | `{name,mode,scope?,rootIds?,password?}` | `201 {account,password,endpoints}` |
| `GET /ftp/accounts/{id}` | 无 | `200 FtpAccount` |
| `PUT /ftp/accounts/{id}` | `{name,disabled,revision,scope?,rootIds?}` | `200 FtpAccount` |
| `PUT /ftp/accounts/{id}/password` | `{revision,password?}` | `200 {account,password,endpoints}` |
| `POST /ftp/accounts/{id}/password/reveal` | 无，要求最近五分钟内的 Passkey 登录 | `200 {name,password}` |
| `DELETE /ftp/accounts/{id}` | 无 | `204` |

账号 `mode` 取 `ftp`、`ftps` 或 `sftp`，各模式的账号独立。创建和换密码时可省略 `password` 生成随机值。列表和详情提供 `passwordChangedAt` 和 `passwordRetrievable`。配置加密密钥后，可用专门的 reveal 接口查看新设密码。过期登录返回 `403 fresh_passkey_required`。第一次设定密钥之前的账号需要轮换一次密码，旧密码仅有哈希。三种密码响应均为 `Cache-Control: no-store`。连接模式为 `plain`、`explicitTls`、`implicitTls` 和 `sftp`。修改账号授权、用户名、启用状态或密码会使旧连接失效。

`scope:"activeHomes"` 将所有在线、当前连接已授权且主目录根已启用的 Mac 映射为 `/mac1/`、`/mac2/` 等顶层目录。根内容是相应账号的 HOME 范围。挂载名根据首次公布的设备名称持久分配，重名附 UUID。此范围使用空的 `rootIds`。需要逐一授权时用 `scope:"grants"` 和指定的 `rootIds`，目录布局为 `/{deviceId}/{rootId}/`。创建时省略 `scope`，有 `rootIds` 则选择 `grants`，否则选择 `activeHomes`。两种范围均使用设备现有目录访问策略，文件网关开放目录浏览及下载。

SFTP 客户端首次连接时校验 `hostKeyFingerprint`，格式为 `SHA256:…`。启用监听且工作进程就绪时 `available:true`。连接运行 SFTP v3 文件子系统。文件下载固定到打开时的版本及 Mac 连接，目录读操作跨页校验版本。登录使用网关账号与密码，管理会话锁定期间已发放的网关账号照常工作。

```json
{"account":{"id":"fcd35110-9677-4fd7-83db-6f59cd838dc8","name":"download-ops","mode":"ftps","disabled":false,"revision":1,"rootIds":["84a38c77-f769-4e27-b6d0-331281675ebd"]},"password":"example-issued-secret","endpoints":[{"mode":"explicitTls","host":"filesharing.example.com","port":2122,"scheme":"ftp","address":"ftp://filesharing.example.com:2122/"}]}
```

## 遥测、诊断和审计

| 方法与路径 | 参数 / 请求体 | 响应 |
| --- | --- | --- |
| `GET /devices/D/status` | 无 | `200 {deviceId,connection,samples:[Snapshot]}` |
| `GET /devices/D/history` | `topic,after,limit,from,to` | `200 {items,cursor,hasMore}` |
| `POST /devices/D/refresh` | `{topics:[...]}` | `202 Job` |
| `GET /devices/D/apps/running` | 无 | `200 Snapshot` 运行程序 |
| `GET /devices/D/apps/installed` | 无 | `200 Snapshot` 安装清单 |
| `GET /devices/D/apps/icon` | `applicationId` 每个应用的 ID | `200 image/png` |
| `GET /devices/D/windows` | `after` 可选窗口修订 UUID，`waitSeconds` 可选 0–10 | `200 WindowSnapshot` 或 `204` 未变化 |
| `GET /devices/D/storage` | 无 | `200 Snapshot` 外接存储 |
| `POST /devices/D/diagnostics` | `{kind}`，`osVersion,uptime,diskSpace,agentHealth`，或 `{kind:"custom",command}` | `202 Job`，`Location` 指向作业 URL |
| `GET /jobs` | `cursor,limit,deviceId` | `200 Page<Job>` |
| `GET /jobs/{id}` | 无 | `200 Job` |
| `GET /jobs/{id}/output` | `after` 为上次收到的分片编号，初次传 `0` | `200 {items:[{index,stream,data}],cursor}` |
| `GET /events` | `deviceId,topic,after,limit,from,to` | `200 {items,cursor,hasMore}` |
| `GET /audit` | `cursor,limit,deviceId,action` | `200 Page<AuditRecord>` |
| `GET /health/live`、`GET /health/ready` | 无 | `200 {status:"live"}` 或 `200 {ready:true}` |

`from/to` 接收 ISO 8601，边界包含。应用事件使用 `applications.changed`，存储事件使用 `storage.changed`。审计游标为字符串序列，响应记录为 `{sequence,time,actor,deviceId,action,detail}`。快照结构为 `{topic,observedAt,stale,value}`，根据设备在线状态与采样时间计算 stale。作业可能为 `queued`、`completed`、`cancelled`、`failed`。

### 窗口实时状态

窗口接口要求 Passkey 会话、已授权的设备连接和 Agent 0.4.8 或更新版本。第一次读取 `GET /api/v1/devices/D/windows` 获取完整 `{revision,observedAt,value}`，最多等待首个样本 4 秒。后续调用带 `after=<revision>&waitSeconds=10`，收到变化后立即返回下一份完整快照，等待期间无变化返回 `204`。省略 `waitSeconds` 的条件读取立即返回。修订号是 UUID，`observedAt` 是服务器收到该次观察的时间。新的快照可以直接替换本地窗口列表。

`value` 包含 `available`、`displays`、`activePid`、`focusStatus`、`focusedWindowId`、`windows` 和 `truncated`。Agent 检测到休眠、锁屏或 WindowServer 不可用时，以 `available:false` 和空列表表示当前会话不可采集。超过每次采集的 1024 个窗口或 32 个显示器上限时置 `truncated:true`。

| 单个窗口字段 | 含义 |
| --- | --- |
| `id,pid,ownerName,layer,alpha` | WindowServer 窗口 ID、所属进程、进程显示名、系统层级与整体透明度。用 PID 可对照运行中的应用清单。 |
| `bounds` | `{x,y,width,height}`，单位为逻辑屏幕点，原点在主屏左上角。副屏可出现负坐标。 |
| `displayId,relativeBounds` | 选与窗口相交面积最大的活动显示器，等面积优先主屏。以该显示器左上角为原点返回整窗位置和大小，无交集时两项为 `null`。 |
| `onScreen,zIndex,frontmost,ownerFrontmost` | `zIndex:0` 是 WindowServer 屏上序列的最前一项，序号递增表示靠后，屏外窗口为 `null`。`frontmost` 标记首个有屏幕交集且 `alpha>0` 的窗口。`ownerFrontmost` 表示窗口属于前台应用。 |
| `focused` | 与运行应用清单共用 Foreground PID。该应用在屏上层级最前的有效窗口为 `true`，其余为 `false`。 |
| `occlusion` | `{state,coveredFraction,occludingWindowIds}`。state 为 `visible`、`partial`、`covered`、`notDisplayed` 或 `unknown`。面积比例按窗口落在屏幕内的区域计算，合并上层完全不透明窗口的矩形，最多列出 16 个实际增加遮挡的窗口 ID。圆角、形状和逐像素透明度会影响实际可见区域。 |

`activePid` 是现有 Foreground 应用的 PID。该应用存在与活动显示器相交且 `alpha>0` 的屏上窗口时，`focusStatus:"foreground"` 并附带 `focusedWindowId`。前台应用无符合条件的窗口时返回 `noFocusedWindow`，图形会话不可采集时返回 `unavailable`。窗口观察沿用现有设备连接授权。

窗口数据取自当前用户的图形会话，服务端在当前连接的短租约内保存最新快照。REST 和 WebSocket 复用同一快照。窗口标题、图像和文本不属于该接口。 [Apple 窗口坐标](https://developer.apple.com/documentation/coregraphics/kcgwindowbounds) · [Apple 窗口元数据权限](https://developer.apple.com/videos/play/wwdc2019/701/?time=986)

```json
{"id":"2204ec63-266b-45d3-8f67-8a088c744b21","deviceId":"144bae60-503d-45e3-8a17-ec7a64886c20","kind":"diagnostics.run","state":"completed","createdAt":"2026-11-19T08:22:00Z","finishedAt":"2026-11-19T08:22:01Z","result":{"stdout":"{\"seconds\":20188}","stderr":"","exitCode":0,"data":{"seconds":20188}},"error":null}
```

预设诊断对应 `/usr/bin/sw_vers`、`/usr/bin/uptime`、`/bin/df -k -l` 与 Agent 健康检查。Agent 0.4.1 起支持 `{"kind":"custom","command":"sysctl -n hw.model"}`，用空格或 Tab 分隔程序名和参数。命令最多 160 个字符、8 个参数。服务端和设备端分别校验，设备直接启动对应的系统程序。每台设备同时执行一项，使用当前用户身份。外部进程时限约 10 秒，每个输出流最多 16 KiB。自定义命令的结果 `data` 为 `null`，输出与退出码使用同一协议。

| 程序 | 可用参数 |
| --- | --- |
| `sw_vers` | 无，或一个 `-productName`、`-productVersion`、`-buildVersion` |
| `uptime`、`whoami` | 无 |
| `df` | `-h`、`-k`、`-l`，支持合并参数 |
| `uname` | `-a`、`-m`、`-n`、`-p`、`-r`、`-s`、`-v`，支持合并参数 |
| `date` | 无，或 `-u` |
| `pmset` | `-g`，可跟 `batt`、`cap`、`custom` 或 `therm` |
| `sysctl` | 可选 `-n`，后接一个或多个 `hw.model`、`hw.ncpu`、`hw.logicalcpu`、`hw.memsize`、`kern.osrelease`、`kern.osversion`、`machdep.cpu.brand_string` |

启动前订阅 `jobs.output` 和 `jobs.changed`。输出事件的 `payload` 形如 `{jobId,index,stream,data}`。编号从 1 递增，`stream` 是 `stdout` 或 `stderr`，`data` 是 Base64 编码的原始字节。分别增量解码两个流的 UTF-8 数据，按 `jobId,index` 去重。丢失 WS 或遇到编号间隙时用 `/jobs/{id}/output?after=...` 读取已保存的分片。诊断的 `jobs.changed` 完成事件附带 `exitCode`。可继续读取 `/jobs/{id}`，结果有 `stdout,stderr,exitCode,data,truncated,timedOut`。`completed` 表示设备返回了退出码，程序成功与否由 `exitCode` 判断。连接失效导致的 `failed` 保留已收到的分片。

### 添加只读诊断命令

以添加无参数的 `arch` 为例。服务端在 `ParseDiagnostic` 的 `executable switch` 增加 `"arch" => arguments.Length == 0,`。Mac 端在 `customCommand` 的 `switch executable` 增加 `case "arch" where args.isEmpty:`，并设置 `path = "/usr/bin/arch"`。两个版本都需要部署。其他命令也应使用固定系统程序路径，并在两端列出相同的允许参数组合。[服务端校验](../src/Server/DataEndpoints.cs#L259) · [Mac 执行前校验](../src/Mac/DiagnosticRunner.swift#L62)

更新后在 Demo 执行 `arch` 并核对架构输出和退出码。再提交带额外参数的 `arch -x`，核对 `400 invalid_diagnostic_command`。

### 远程终端会话

Agent 0.5.9 起，SQLite 持久化终端会话、命令、PTY 输出、退出码和生命周期。记录归属于创建时的 Passkey 管理员，重新解锁可查询历史。每台 Mac 同时可运行一个会话，会话中一次执行一条命令。关闭网页、锁定管理后台、网络断开和服务端重启都会保留 Mac 上的 PTY。断线期间的新增输出保存在 Mac 的私有目录，服务恢复后自动按序入库。重启 Mac 或 Agent 会结束原进程，已保存的会话和输出仍可查询。

以下路由均相对于 `/api/v1/devices/{id}/diagnostics/sessions`。

| 方法 | 路径 | 请求与响应 |
| --- | --- | --- |
| GET | `/` | 用 `limit` 和 `cursor` 分页查询会话。列表项含首条已提交命令 `firstCommand`，第一页同时返回 `active` 会话。 |
| POST | `/` | 发送 `{}` 使用 HOME，或以 `{"rootId":"<UUID>"}` 选择共享根。返回 `201 TerminalView`。 |
| GET | `/{sessionId}` | 查询状态、当前命令和连接能力。 |
| POST | `/{sessionId}/commands` | 发送 `{"line":"uname -m"}`，返回 `202 {commandId}`，实际启动及退出通过帧报告。 |
| POST | `/{sessionId}/interrupt` | 向当前运行的命令发送中断，返回 `204`。 |
| POST | `/{sessionId}/input` | 发送终端输入帧，返回 `204`。 |
| GET | `/{sessionId}/ws?after=0` | 接收实时或历史输出，也可发送输入帧。需要同源 `Origin` 与 Passkey 会话 cookie。 |
| GET | `/{sessionId}/output?after=0` | 返回同一游标之后的持久化帧。 |
| GET | `/{sessionId}/transcript` | 下载查询时点的完整 NDJSON 记录。 |
| POST | `/{sessionId}/terminate` | 返回 `202` 并保存终止意向。Mac 确认关闭 PTY 后，记录为已终止。 |
| DELETE | `/{sessionId}` | 删除已终止的会话及完整记录，返回 `204`。活动会话返回 `409 terminal_still_running`。 |

`TerminalView.state` 为 `starting`、`open`、`terminating` 或 `terminated`。`connected` 表示 PTY 已绑定当前设备连接，`canControl` 表示当前连接已授权并可接受命令。断线期间 `commandId` 和 `commandStarted` 显示最后确认的状态。重新连接后的显示和输出补传可自动恢复。提交新命令、按键和中断前需授权当前设备连接。明确撤销设备访问或共享根授权会排队停止相关会话。

WebSocket 和 REST 的输出页使用 `{items,cursor,closed,truncated,hasMore,session}`。每页最多 256 帧。按 `index` 和 `cursor` 续读到 `hasMore:false` 获得完整记录。`truncated` 在持久化实现中为 `false`。`closed` 表示会话已终止且记录已读到末尾。帧的 `at` 是 Unix 秒级时间戳。

| `kind` | 内容 |
| --- | --- |
| `ready` | PTY 就绪，可带原生 `prompt` 和交互能力标记 `interactive`。 |
| `command` | 已持久化的命令请求，含 `commandId`、`line` 与当时的提示符。 |
| `started` | 进程已启动并可接收按键。 |
| `output` | `commandId` 与 Base64 `data`，包含合流的 PTY STDOUT/STDERR 字节及终端控制序列。 |
| `exit` | `commandId`、实际 `exitCode`、可选错误 `code` 和新的提示符。 |
| `terminating`、`closed` | 终止意向或确认结果及原因 `code`。 |

输入帧用 UUID `id` 区分。按键帧为 `{kind:"keys",id,commandId,data}`，`data` 为最多 4096 字节的 Base64。尺寸帧为 `{kind:"resize",id,rows,columns}`，行数 2–160，列数 2–300。WebSocket 以 `{type:"input",id,code}` 确认，成功时 `code:null`。确认丢失可用同一 `id` 通过 REST 重试。原始按键请求不会单独归档，程序回显属于 PTY 输出。 [AsyncAPI](asyncapi.yaml)

## Bark 与 Telegram 通知

`/notifications` 提供渠道、事件目录、规则、预览、目录监听状态、测试消息和投递历史。管理 WebSocket 可订阅全局 `notifications.changed`，配合通知自己的回放游标和 REST 数据。完整请求、变量及授权语义见 [Milestone 3 通知 API](notifications.md)。

## 原生对话框和本地通知

两个接口都要求 Passkey 会话和已授权的在线设备连接，并返回 `202 Job` 与作业位置。订阅 `jobs.changed` 接收完成提示，再读取 `GET /jobs/{id}`。WebSocket 不可用时轮询这个作业 API。

向 `POST /devices/D/interactions/dialogs` 发送以下请求。Agent 0.4.2 起使用应用自身图标，`icon` 可省略。选项 1–3 个，ID 必须唯一，使用 1–32 个英文字母、数字、横线或下划线。标题最多 100 字符，提示最多 1000 字符，按钮最多 40 字符。超时范围 10–120 秒，默认 90 秒。文本输入默认关闭，开启 `textRequired` 时先开启 `askText`。

```json
{"title":"维护确认","message":"请选择是否允许进入维护窗口，并填写原因。","choices":[{"id":"allow","label":"同意"},{"id":"deny","label":"暂缓"}],"askText":true,"textRequired":true,"timeoutSeconds":60}
```

Agent 0.4.4 起使用独立进程中的 AppKit `NSAlert` 置顶显示应用图标、请求标题、提示、可选输入框及按钮。从 Agent 0.4.5 起，弹窗显示在指针所在屏幕正中间。Agent 0.4.6 起只显示请求中填写的选项。两个标签能放下时，AppKit 横排按钮，首选项为默认按钮。Escape 可取消。每台设备同时展示一个请求。作业的 `result` 为 `{outcome,choiceId,text,respondedAt}`，结果 `submitted` 携带选择与最多 1024 字符的输入，`dismissed` 和 `expired` 的选择与输入为空。已锁定、已注销或退出当前用户的 Mac 不能答复。取消管理会话、撤销远程授权或设备断线会结束进行中的显示。客户端会回收超时或出错的弹窗进程。[AppKit 布局说明](https://developer.apple.com/documentation/macos-release-notes/appkit-release-notes-for-macos-11)

选项可指定 `isPrimary`。所有选项都省略时，Mac 继续使用首选项作为默认按钮。提供时，最多一个选项可以为 `true`。显式提供 `false` 且没有任何 `true` 时，新版 Agent 不设默认按钮。旧 Agent 继续使用首选项。档案保留此选项配置以供再次发送。

Agent 0.4.3 起支持遮蔽企业审批码。提交 `askText:true,maskText:true`，使用 `textRequired` 选择必填或选填。Mac 使用 `NSSecureTextField`，点击选项时按原样回传输入值。创建请求的管理员通过 `GET /jobs/{id}` 的 `result.text` 获取审批码。WebSocket 完成事件只包含作业标识、状态与种类。设备通道使用独立的 `interaction.dialog.masked` 命令，旧 Agent 会返回 `unsupported`。 [Apple NSSecureTextField](https://developer.apple.com/documentation/appkit/nssecuretextfield)

### 自定义 Alert 图标

| 方法与路径 | 请求 | 成功响应 |
| --- | --- | --- |
| `GET /alert-icons` | 无 | `200 [{id,name,createdAt}]` |
| `POST /alert-icons?name=On-call` | `Content-Type: image/png`，原始 PNG 字节 | `201 {id,name,createdAt}` 和 `Location` |
| `GET /alert-icons/{iconId}` | 无 | `200 image/png` |
| `DELETE /alert-icons/{iconId}` | 无 | `204` |

图标库按管理员隔离，要求已解锁的会话。上传支持最大 1,048,576 字节、1024 × 1024 像素的静态 PNG，名称最长 80 字符。服务端验证并重新编码为最长边不超过 128 像素的 PNG。每个管理员最多保存 64 个图标。读图响应禁止缓存，上传和删除记入审计。

发送 Alert 时在请求加上 `"iconId":"<图标 UUID>"`。省略时显示 FileSharing 应用图标。服务端通过当前已授权连接发送图标字节，支持 WSS 与 HTTPS 回退。设备连接有 `customAlertIconsSupported:true` 时可使用自定义图标。旧 Agent 返回 `409 custom_alert_icons_unsupported`。图标档案保存 `request.iconId`，再次发送时可沿用。图标删除后，既有记录可读，重发时需改选。找不到图标返回 `404 alert_icon_not_found`。

### 自定义输入框

Agent 0.5.1 起，可在同一个 NSAlert 中按顺序显示 1–6 个输入框。使用 `textFields` 数组发送配置。每个字段的 `id` 在数组内唯一，格式与选项 ID 相同。`hintText` 为输入框为空时显示的提示，最多 120 个 UTF-16 码元。`defaultText` 为原样预填的值，最多 1024 个 UTF-16 码元。`disabled`、`required`、`maskText` 各自默认为 `false`。禁用项只显示预填值。启用且必填的输入框填上非空白内容后才可提交。遮蔽字段使用原生 NSSecureTextField。 [Apple AppKit 附件视图](https://developer.apple.com/documentation/appkit/nsalert/accessoryview)

```json
{
  "title": "维护确认",
  "message": "请填写本次操作的确认信息。",
  "choices": [{"id": "submit", "label": "提交"}],
  "textFields": [
    {"id": "reason", "hintText": "维护原因", "defaultText": "计划维护", "required": true},
    {"id": "reference", "hintText": "工单号", "defaultText": "CHG-42", "disabled": true},
    {"id": "approval", "hintText": "企业审批码", "maskText": true, "required": true}
  ],
  "timeoutSeconds": 60
}
```

提交后，`GET /jobs/{id}` 的 `result.textValues` 返回逐字段结果，例如 `{"reason":"计划维护","approval":"00-APP-42"}`。值保留原始空格。启用的选填空框返回空字符串，禁用项仅在 Mac 本地展示。表单模式的 `result.text` 为 `null`。取消或超时只返回原有结果字段。浏览器 WebSocket 仍只发布作业状态。表单使用 `interaction.dialog.form` 设备命令，经 WSS 或 HTTPS 回退交付。旧版 Agent 会返回 `unsupported`。使用表单时省略 `askText`、`textRequired`、顶层 `maskText` 和 `requireLocalAuthentication`。

### 本机身份验证

选项需要本机身份验证时，使用 `requireLocalAuthentication:true`，并省略 `askText` 和 `textRequired`。选择选项后，macOS 使用系统窗口验证设备所有者。密码与 Touch ID 均由系统处理。验证通过时，结果额外包含 `locallyAuthenticated:true`，`text` 为 `null`。 [Apple LocalAuthentication](https://developer.apple.com/documentation/LocalAuthentication/LAPolicy/deviceOwnerAuthentication)

向 `POST /devices/D/interactions/notifications` 提交 `{"title":"维护提醒","message":"18:00 开始维护。","sound":false}`。标题最多 100 字符，正文最多 500 字符，声音默认关闭。用户可通过首次启动权限策略或 [本机通知授权命令](deployment.md#macos-拖装-dmg) 申请权限。成功的 `result` 为 `{status:"scheduled",scheduledAt}`，表示系统接受本地通知，展示行为遵从 macOS 设置。未获授权时作业失败并给出 `notification_permission_required`。

### 交互与剪贴板历史

以下查询使用 Passkey 管理会话。设备离线后仍可读取，表单答复限原发起管理员读取。两个列表均按入库顺序从新到旧返回 `{items,nextCursor}`，支持 `limit`（默认 50，范围 1–200）。下一页传上次的 `nextCursor` 作为 `cursor`。列表或详情中的序号使用字符串。设备不存在时返回 `404 device_not_found`，此设备下找不到记录时返回 `404 record_not_found`。

| 方法与路径 | 返回 |
| --- | --- |
| `GET /devices/D/interactions/dialogs` | 原生对话框答复摘要 `{id,sequence,deviceId,title,outcome,choiceId,createdAt,recordedAt}`。`id` 等于作业 ID。 |
| `GET /devices/D/interactions/dialogs/{recordId}` | `{record,request,result}`。`record` 是摘要，`request` 包含标题、提示、选项和字段配置，`result` 是通过校验的原始答复。 |
| `GET /devices/D/clipboard/records` | 剪贴板变更记录。每项包含 `{id,deviceId,event,occurredAt,recordedAt,content}`。 |
| `POST /devices/D/clipboard/records/search` | `{query,cursor?,limit?}`，对该设备的归档内容搜索，返回同样的分页结构。 |
| `GET /devices/D/clipboard/records/{recordId}` | 单条剪贴板变更记录，字段与列表项相同。 |

表单提交、取消和超时的有效设备答复都会入档。`result` 保留 `outcome`、`choiceId`、`text` 和 `respondedAt`，有自定义文本答复时另含 `textValues`。通过本机身份确认时含 `locallyAuthenticated`。详情中的字段配置包含 `id`、`hintText`、`disabled`、`required` 和 `maskText`。预填值只用于原始请求。WebSocket `jobs.changed` 仍发送作业状态，用它的 `payload.id` 查询详情。失败、服务端撤销等无设备答复的状态仍从作业 API 查询。

剪贴板详情中的 `id` 等于 `clipboard.changed` 实时事件的 `item.sequence`。`occurredAt` 为客户端发现变化的时间，`recordedAt` 为服务端入库时间。支持读取剪贴板内容的 Agent 在 macOS 授权允许时上报文本，无法读取时使用 `"N/A"`。服务端原样保存 `content`。旧 Agent 只上报时间时，记录的 `content` 为 `null`。 [设备上报格式](architecture.md#通信协议)

搜索词去除首尾空白后须含 1–200 个 UTF-16 码元。搜索匹配已归档文本的字面子串，忽略大小写，`%` 和 `_` 按普通字符匹配。服务端在分页前筛选，续页沿用同一个 `query`，传入上页的 `nextCursor`。无文本的记录不匹配。搜索词放在 JSON 请求体中，实时事件继续只发布时间和记录标识。

```json
{"id":"1203","deviceId":"144bae60-503d-45e3-8a17-ec7a64886c20","event":"clipboard.changed","occurredAt":"2026-11-19T08:22:00Z","recordedAt":"2026-11-19T08:22:01Z","content":"N/A"}
```

两类档案独立于作业和实时事件的保留窗口。数据库迁移会导入旧库中仍可用的记录。旧表单答复的原请求配置未保留时，`request` 和 `record.title` 返回 `null`。 [可执行请求示例](../FileSharing.http)

## WebSocket 订阅

连接 `GET /api/v1/events/ws`，携带同源 Cookie 和 Origin。服务器先发送 `ready`。客户端为每个订阅选一个 1–64 字符的 `id`。订阅所收事件带同一个 id，可按 `sequence` 去重。每条连接最多 16 个订阅。

```json
{"type":"ready","cursor":"1202"}
```

```json
{"type":"subscribe","id":"browse-folder","deviceId":"144bae60-503d-45e3-8a17-ec7a64886c20","topic":"files.changed","rootId":"84a38c77-f769-4e27-b6d0-331281675ebd","path":"project"}
```

```json
{"type":"subscribed","id":"browse-folder","cursor":"1202","snapshotRequired":true}
```

```json
{"type":"event","id":"browse-folder","item":{"sequence":"1203","deviceId":"144bae60-503d-45e3-8a17-ec7a64886c20","topic":"files.changed","time":"2026-11-19T08:22:00Z","payload":{"watchId":"93327b87-7c53-4a91-85c3-78105b3916b8","rootId":"84a38c77-f769-4e27-b6d0-331281675ebd","path":"project","change":{"watchId":"93327b87-7c53-4a91-85c3-78105b3916b8","kind":"delta","previousRevision":"directory-snapshot","revision":"directory-snapshot-next","changes":[{"kind":"renamed","fromPath":"project/plan.pdf","entry":{"name":"revised.pdf","path":"project/revised.pdf","kind":"file","addedAt":"2026-11-19T08:21:30Z","version":"next-version"}}]}}}}
```

目录增量的 `entry.addedAt` 来自对应目录快照。旧版 Agent 的增量消息可能省略该字段。

```json
{"type":"unsubscribe","id":"browse-folder"}
```

```json
{"type":"unsubscribed","id":"browse-folder"}
```

普通主题包括所有[设备样本及事件](telemetry.md)。连接后可在 subscribe 传 `after` 续收历史。遇到 WebSocket 断线时用 `GET /events?deviceId=D&topic=...&after=...` 读取同一游标之后的事件，逐页读取到 `hasMore:false`。若服务端返回 `410 resync_required`，读取最新快照并重新订阅。错误帧为 `{type:"error",id,code}`。管理会话撤销后服务器以 1008 关闭。

窗口订阅使用同一个 WS 地址与独立的窗口修订号。首订阅省略 `after`，服务端先确认订阅，再发送完整窗口快照。

```json
{"type":"subscribe","id":"window-layout","deviceId":"144bae60-503d-45e3-8a17-ec7a64886c20","topic":"windows.changed"}
```

窗口事件的 `item.payload` 是上面的 `WindowSnapshot`，`item.sequence` 等于 `payload.revision`。连续拖动时会合并采样与发送之间的状态，后续帧包含当前坐标、大小、层级、遮挡和焦点。重连时可以在 `after` 传上次的窗口修订 UUID。WS 不可用时使用 `GET /devices/D/windows` 条件读取。连接授权结束后会收到对应的订阅错误，重新授权当前连接后重新订阅。

目录订阅使用 `added`、`removed`、`updated`、`renamed`，或者 `change.kind:"resync_required"`。目录初订阅和重连须拉取新的 REST 快照。事件前置版本与当前快照不符时也重新读取。目录变更经 WebSocket 投递，失去 WebSocket 时可通过 REST 周期拉取目录。这一机制允许授权撤销立即停止目录推送。

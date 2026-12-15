# QQ 机器人功能与启用步骤

更新后端和面板并重启服务。启动时会补齐群状态、反馈、用户资料等数据表。部署前可先备份现有数据库。升级不会向 QQ 发布指令面板或菜单。

## 在一个测试群中验证

1. 直接 @Mutter 发送 `/status`。查看 QQ 的消息接收范围、主动推送开关、机器人身份和管理权限，再核对本地响应模式与择机发言开关。没有收到过对应事件时显示“未知”。QQ 只下发 @ 或有限上下文时，群摘要与择机观察可能不完整。
2. 打开管理面板的「群管理 → QQ 能力」，点「从 QQ 同步」读取群名、人数和机器人权限。本地备注保留。机器人会按群保存后续权限变化。关闭 QQ 主动推送会阻止主动发送，普通提问仍可被动回复。
3. 填写群规，点「保存公告设置」，再用「预览已保存的公告」或群内 `/notice` 查看。需要问答时勾选「按需读取」并保存，再 @Mutter 问“本周活动几点？”或“新成员有什么要求？”。
4. 需要 QQ 客户端的快捷入口时，点「发布到本群」并确认。Mutter 在该群创建或更新自己的六条指令，包括群状态、搜索、当前人设、公告、记忆状态和群摘要。群摘要仍由服务端校验管理员身份。
5. 在「私聊管理」可以同步昵称和头像。「发布 QQ 菜单」对所有私聊用户生效，合并已有菜单与新对话、联网搜索、帮助入口。已有项目过多时会停止发布。搜索需要在 `/search` 后填写问题。

群信息、群内状态、公告接口可能分别需要 QQ 白名单。返回 `11253` 时相应查询不可用，其他已取得的状态仍可查看。[群内状态](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_groups_group_openid_bot_state.get.html) · [群公告](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_groups_group_openid_announces.get.html) · [群指令面板](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_panels.post.html) · [私聊菜单](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_menu.put.html)

## 群消息和使用权限

- **@ 识别** 优先使用专门的 @ 事件和全量消息中的 `mentions[].is_you`。只有缺少有效结构化信息时才使用群里的旧识别码。@ 全体不会单独触发问答。相同提问走现有的消息去重流程。
- **引用回复** 在群内直接 @Mutter 时，回复默认显示本条提问的预览。即使提问者引用了其他内容，回复也指向提问本身。合并补充消息时引用最后一条。QQ 没有提供有效索引时仍然回复正文。择机发言、未 @ 的指令、按钮回调和私聊不会自动引用。参见 [群 @ 事件](https://bot.q.qq.com/wiki/develop/api-v2/autogen/event/group_at_message_create.html) 与 [发送群聊消息](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_groups_group_openid_messages.post.html)。
- **回复顺序** 同群用户的提问和指令保持顺序，不同群可并发。同群正在生成的择机评估会为用户请求让位，已进入发送阶段的消息继续等回执。
- **群公告** 默认关闭自动读取。开启后，公告、群规、群活动等关键词可触发本群查询。每次最多取 10 条文字，带日期发送给配置的模型，并要求回答标明日期。手填资料限 1200 字，可用于补充活动时间和群规。关闭时仍能通过 `/notice` 查看手填内容。请勿填入不适合群成员查看的资料。
- **全体提醒** 群主或管理员直接 @Mutter 发送 `/announce 确认 正文`，正文限 500 字。仅在已确认机器人为群主或管理员并获准 @ 全体时发送。此命令会真实通知群成员，请按需使用。每日额度由 QQ 执行，发送失败时不会改走主动消息。
- **临时暂停** 群主或管理员可 @Mutter 发送 `/proactive pause 30m`，也可用 `2h` 或 `1d` 等时长，范围为 1 分钟到 7 天。仅暂停本群择机发言，普通 @ 提问仍按原规则处理。用 `/proactive status` 查看状态，或用 `/proactive resume` 提前解除。暂停在重启后保留，到期自动解除，原有开关、静默时段与配额继续生效。
- **多人编辑** 群指令和面板共用群配置。若保存时提示配置已变更，先刷新，再核对最新设置并重新提交。公告加载失败时可重试，读取成功后再编辑保存。
- **回复时效** 择机发言按 60 分钟判断被动回复是否可用。静默时段、冷却、配额和话题判断仍生效。进退群、加好友事件同时兼容数字及字符串时间戳，私聊推送开关兼容 `openid` 和 `user_openid`。
- **分享与引用** 分享卡片只取来源、标题和描述，未读取原文或视频。私聊引用可使用消息自带的引用内容，按索引补查本地历史时遵守 `/new` 的会话边界。

## 私聊、图文和按钮

「私聊管理」中的「仅允许白名单」默认关闭，未配置的用户可以私聊。开启前请先添加并启用需要保留的用户。开启后，只有列表中已启用的用户可以私聊。移除用户会恢复当前的默认权限。如需始终拒绝某人，请将该用户设为禁用。

在「群管理」或「私聊管理」顶部打开「QQ 回复设置」。两个入口共用同一套全局设置。保存后，以下八项写入数据库并优先于配置文件。除「订阅互动事件」需要重启 Mutter 外，其余设置对后续回复立即生效。保存不会发布 QQ 菜单或群指令面板。

「恢复配置文件」会清除这八项面板设置，并恢复服务启动时读取的值。配置键见 [示例设置](../src/Mutter.Web/appsettings.example.json) 的 `Mutter.RichUi`。配置文件中的群白名单和其他限制继续生效。「群管理 → QQ Markdown」单独指定的群发送范围优先于此处的默认 Markdown 设置。

| 设置 | 默认值 | 生效范围 |
| --- | --- | --- |
| `MessageReference` | `true` | 群内 @ 默认引用提问，独立于 `Enabled` 和 `Markdown`，受 `GroupAllowList` 限制。旧配置显式写了 `false` 时，可在面板开启「群聊 @ 引用提问」。 |
| `PrivateTyping` | `true` | 私聊 AI 回答或搜索等待约 1.3 秒后尝试发送输入提示。 |
| `PrivateStreaming` | `true` | 私聊纯文字问答使用兼容 OpenAI Chat Completions 的流式输出。短回复、图片、Gemini 及内建搜索等场景仍可整条发送。 |
| `SearchCards` | `true` | 已允许 Markdown 的会话中，搜索结果只有一个 HTTPS 出处、配图来源与其一致、正文不超过 200 字时尝试图文卡片。其他结果保留 Markdown 或文字。 |
| `Enabled` | `false` | 启用富消息，包括默认 Markdown 和按钮。 |
| `Markdown` | `true` | 启用富消息后，默认使用 Markdown。 |
| `InteractionIntent` | `false` | 获得 QQ 互动事件权限后开启，接收按钮、赞踩和清空会话事件。 |
| `KeyboardMode` | `None` | 开启富消息和 Markdown 后，`Command` 在 `/help` 中显示指令按钮，`Callback` 可使用回调。互动不可用时退回指令按钮。 |

私聊输入提示和流式发送分别受自己的开关控制。富消息总开关 `Enabled` 默认关闭。使用按钮时需要开启 `Enabled` 和 `Markdown`，并检查 `GroupAllowList`。群 Markdown 也可通过面板单独配置。平台明确拒绝特定格式时尝试兼容格式，发送结果不明时停止重发，避免重复回复。

在「QQ 能力」和「私聊管理」可分别查看群与私聊的赞踩汇总及最近 20 条收到反馈的消息。重复投票只保留当前选择，取消后从统计中移除。私聊的“清空会话”与 `/new` 都从下一轮开始使用新上下文，历史记录仍保留。实际可用入口取决于 QQ 客户端和账号权限。

[互动事件](https://bot.q.qq.com/wiki/develop/api-v2/autogen/event/interaction_create.html) · [私聊流式消息](https://bot.q.qq.com/wiki/develop/api-v2/autogen/api/v2_users_user_openid_stream_messages.post.html) · [消息时效](https://bot.q.qq.com/wiki/develop/api-v2/server-inter/message/overview.html)

## 离线验证

在仓库根目录执行 `dotnet run --project tools/ProactiveCheck -- --qq-only`。测试使用临时数据库和模拟 HTTP，不会调用真实 QQ 接口。浏览器测试可在 `web` 目录运行 `npm exec -- playwright test qqFeatures.spec.mjs`。

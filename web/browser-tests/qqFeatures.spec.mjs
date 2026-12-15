import { test, expect } from '@playwright/test'

async function fixture(page) {
  const writes = []
  const defaults = {
    messageReference: true, privateTyping: true, privateStreaming: true, searchCards: true,
    enabled: false, markdown: true, keyboardMode: 'None', interactionIntent: false
  }
  let saved = null
  const state = { scope: 'only_mention', scopeText: '仅 @', proactive: false, role: 'member', manualNotice: '周一例会' }
  await page.route('**/hub/**', route => route.fulfill({ status: 503, body: '' }))
  await page.route('**/api/**', route => {
    const req = route.request()
    const path = new URL(req.url()).pathname
    if (req.method() !== 'GET') writes.push(path)
    if (path === '/api/qq/reply-settings') {
      if (req.method() === 'PUT') saved = req.postDataJSON()
      if (req.method() === 'DELETE') saved = null
      return route.fulfill({ json: {
        settings: saved || defaults, hasOverride: !!saved, restartRequired: !!saved?.interactionIntent,
        allowListGroupCount: 0, interactionEventsReady: false
      } })
    }
    const mock = {
      '/api/status': { isConnected: true },
      '/api/groups': [{ groupOpenId: 'G1', name: '合成群', config: { isEnabled: true } }],
      '/api/groups/private-chats': [{ userId: 'U', nickname: '合成用户', isEnabled: true }],
      '/api/qq/groups/G1': { state },
      '/api/qq/groups/G1/sync': { state, warnings: ['info 未获 QQ 白名单权限'] },
      '/api/qq/groups/G1/notices': { text: '管理员补充\n周一例会' },
      '/api/qq/feedback': { likes: 5, dislikes: 1, latest: [] }
    }
    return route.fulfill({ json: mock[path] || [] })
  })
  return writes
}

test('本群 QQ 权限、公告与指令面板互相独立', async ({ page }) => {
  const writes = await fixture(page)
  await page.goto('/#/groups')
  await page.getByRole('button', { name: 'QQ 能力' }).first().click()
  await expect(page.getByText('本群普通消息接收受限', { exact: false })).toBeVisible()
  await page.getByText('从 QQ 同步').click()
  await expect(page.getByText('info 未获 QQ 白名单权限')).toBeVisible()
  await page.getByPlaceholder('管理员补充的群规或活动信息').fill('周二例会')
  await page.getByText('保存公告设置').click()
  await expect(page.getByText('本群公告设置已保存')).toBeVisible()
  await page.getByText('发布到本群').click()
  await expect(page.getByText('将这六条指令发布到本群的 Mutter 面板？')).toBeVisible()
  expect(writes).toEqual(['/api/qq/groups/G1/sync', '/api/qq/groups/G1/notices'])
})

test('私聊资料同步不触发全局菜单更新', async ({ page }) => {
  const writes = await fixture(page)
  await page.goto('/#/private-chats')
  await page.getByText('同步资料').click()
  await expect.poll(() => writes).toEqual(['/api/qq/users/U/sync'])
  await page.getByText('发布 QQ 菜单').click()
  await expect(page.getByText('向所有私聊用户的菜单添加', { exact: false })).toBeVisible()
  expect(writes).toHaveLength(1)
})

test('群聊与私聊共享回复设置，恢复配置不发布菜单', async ({ page }) => {
  const writes = await fixture(page)
  await page.goto('/#/groups')
  const open = () => page.getByRole('button', { name: 'QQ 回复设置' }).click()
  const dialog = page.getByRole('dialog', { name: 'QQ 回复设置' })
  const toggle = name => dialog.getByRole('switch', { name, exact: true })
  await open()
  for (const label of ['群聊 @ 引用提问', '私聊输入提示', '私聊流式回复', '搜索图文卡片', '启用富消息', '订阅互动事件']) {
    await toggle(label).locator('..').click()
  }
  await dialog.locator('.el-select').filter({ has: page.getByRole('combobox', { name: '帮助菜单按钮' }) }).click()
  await page.getByRole('option', { name: '回调按钮' }).click()
  const put = page.waitForRequest(r => r.method() === 'PUT' && r.url().endsWith('/qq/reply-settings'))
  await dialog.getByRole('button', { name: '保存设置' }).click()
  expect((await put).postDataJSON()).toEqual({
    messageReference: false, privateTyping: false, privateStreaming: false, searchCards: false,
    enabled: true, markdown: true, keyboardMode: 'Callback', interactionIntent: true
  })
  await expect(dialog).toBeHidden()
  await page.goto('/#/private-chats')
  await page.setViewportSize({ width: 390, height: 780 })
  await open()
  await expect(dialog.getByText(/重启 Mutter 后生效/)).toBeVisible()
  await expect(toggle('群聊 @ 引用提问')).not.toBeChecked()
  await expect(toggle('订阅互动事件')).toBeChecked()
  await expect(dialog.getByText('回调按钮', { exact: true })).toBeVisible()
  await dialog.getByText('恢复配置文件').click()
  await page.getByRole('button', { name: '确认恢复' }).click()
  await expect(dialog).toBeHidden()
  await open()
  await expect(toggle('群聊 @ 引用提问')).toBeChecked()
  await expect(toggle('订阅互动事件')).not.toBeChecked()
  await expect(dialog.getByText('恢复配置文件')).toHaveCount(0)
  await dialog.getByText('取消').click()
  expect(writes).toEqual(['/api/qq/reply-settings', '/api/qq/reply-settings'])
})

test('回复设置保存失败后保留编辑，取消后重新读取', async ({ page }) => {
  const writes = await fixture(page)
  await page.route('**/api/qq/reply-settings', route => route.request().method() === 'PUT'
    ? route.fulfill({ status: 503, json: { error: '暂时无法保存设置' } })
    : route.fallback())
  await page.goto('/#/groups')
  const open = () => page.getByRole('button', { name: 'QQ 回复设置' }).click()
  const dialog = page.getByRole('dialog', { name: 'QQ 回复设置' })
  const streaming = dialog.getByRole('switch', { name: '私聊流式回复' })
  await open()
  await streaming.locator('..').click()
  await dialog.getByText('保存设置').click()
  await expect(page.getByText('暂时无法保存设置')).toBeVisible()
  await expect(streaming).not.toBeChecked()
  await dialog.getByText('取消').click()
  await expect(dialog).toBeHidden()
  await open()
  await expect(streaming).toBeChecked()
  expect(writes).toHaveLength(0)
})

test('群公告读取失败不能覆盖原内容，重试后恢复', async ({ page }) => {
  const writes = await fixture(page)
  await page.route('**/api/qq/groups/G1', r => r.fulfill({ status: 503, json: {} }), { times: 1 })
  await page.goto('/#/groups')
  await page.getByRole('button', { name: 'QQ 能力' }).first().click()
  const save = page.getByText('保存公告设置')
  await expect(save).toBeDisabled()
  await page.getByText('重试', { exact: true }).click()
  await expect(page.getByPlaceholder('管理员补充的群规或活动信息')).toHaveValue('周一例会')
  await expect(save).toBeEnabled()
  expect(writes).toEqual([])
})

test('统计切换失败后显示上次成功的天数', async ({ page }) => {
  await fixture(page)
  await page.route('**/api/chat/usage?*', r => r.request().url().includes('days=30')
    ? r.fulfill({ status: 503, json: {} })
    : r.fulfill({ json: { summary: { callCount: 27 } } }))
  await page.goto('/#/ai-stats')
  await expect(page.getByText('27', { exact: true })).toBeVisible()
  await page.getByText('30 天', { exact: true }).click()
  await expect(page.getByText('加载失败，仍显示最近 7 天的数据')).toBeVisible()
  await expect(page.locator('.el-radio-button.is-active')).toHaveText('7 天')
})

test('没有备注时按 QQ 群名查找', async ({ page }) => {
  await fixture(page)
  await page.route('**/api/groups', r => r.fulfill({ json: [{ groupOpenId: 'G1', qqName: '测试群名' }] }))
  await page.goto('/#/chat')
  await page.getByPlaceholder('查找群聊').fill('测试群名')
  await expect(page.locator('.group-button').filter({ hasText: '测试群名' })).toHaveCount(1)
})

test('严格白名单须确认才生效', async ({ page }) => {
  await fixture(page)
  let strict = false
  await page.route('**/api/groups/private-policy', r => {
    if (r.request().method() === 'PUT') strict = r.request().postDataJSON().allowListOnly
    return r.fulfill({ json: { allowListOnly: strict } })
  })
  await page.goto('/#/private-chats')
  await page.getByText('仅允许白名单').click()
  await expect(page.getByText('切换私聊权限')).toBeVisible()
  expect(strict).toBe(false)
  await page.locator('.el-message-box__btns .el-button--primary').click()
  await expect(page.getByText('仅响应列表中已启用的用户。')).toBeVisible()
  expect(strict).toBe(true)
})

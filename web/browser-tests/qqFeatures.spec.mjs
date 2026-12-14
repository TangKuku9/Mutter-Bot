import { test, expect } from '@playwright/test'

async function fixture(page) {
  const writes = []
  const state = { scope: 'only_mention', scopeText: '仅 @', proactive: false, role: 'member', manualNotice: '周一例会' }
  await page.route('**/hub/**', route => route.fulfill({ status: 503, body: '' }))
  await page.route('**/api/**', route => {
    const req = route.request()
    const path = new URL(req.url()).pathname
    if (req.method() !== 'GET') writes.push(path)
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

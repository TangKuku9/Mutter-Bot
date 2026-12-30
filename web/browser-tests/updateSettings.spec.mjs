import { test, expect } from '@playwright/test'

async function openSettings(page, settings) {
  const requests = []
  await page.route('**/hub/**', route => route.fulfill({ status: 503, body: '' }))
  await page.route('**/api/**', route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    if (path === '/api/update/settings' && request.method() === 'GET') {
      return route.fulfill({ json: settings })
    }
    if (path === '/api/update/test-source' || path === '/api/update/settings') {
      requests.push(request.postDataJSON())
      const mirrorHost = request.postDataJSON().source === 'github' ? 'gh-proxy.com' : null
      return route.fulfill({ json: { reachable: true, signatureStatus: 'valid', mirrorHost } })
    }
    return route.fulfill({ json: {} })
  })
  await page.goto('/#/about')
  await page.getByRole('button', { name: '更新设置' }).click()
  const dialog = page.getByRole('dialog', { name: '更新设置' })
  await expect(dialog.getByRole('button', { name: '测试更新源' })).toBeEnabled()
  return { dialog, requests }
}

test('官方更新无需填写地址和公钥，测试和保存只提交来源与更新方式', async ({ page }) => {
  const official = { source: 'github', mode: 'auto' }
  const { dialog, requests } = await openSettings(page, { ...official, publicKey: 'built-in' })
  await expect(dialog.getByText(/自动尝试第三方镜像.*无需配置/)).toBeVisible()
  await expect(dialog.getByRole('textbox')).toHaveCount(0)
  await dialog.getByRole('button', { name: '测试更新源' }).click()
  await expect(dialog.getByText('源可用')).toBeVisible()
  await expect(dialog.getByText('镜像 · gh-proxy.com')).toBeVisible()
  await dialog.getByRole('button', { name: '保存' }).click()
  await expect(dialog).toBeHidden()
  expect(requests).toEqual([official, official])
})

test('保留已有镜像配置，切回官方源时不提交镜像参数', async ({ page }) => {
  const mirror = { source: 'mirror', mode: 'full', manifestUrl: 'https://example.com/update.json', publicKey: 'mirror-key' }
  const { dialog, requests } = await openSettings(page, mirror)
  await expect(dialog.getByRole('textbox', { name: '清单地址' })).toHaveValue(mirror.manifestUrl)
  await expect(dialog.getByRole('textbox', { name: '签名公钥' })).toHaveValue(mirror.publicKey)
  await dialog.getByRole('button', { name: '测试更新源' }).click()
  await expect(dialog.getByText('源可用')).toBeVisible()
  await dialog.getByText('GitHub 优先').click()
  await expect(dialog.getByText('源可用')).toBeHidden()
  await expect(dialog.getByRole('textbox')).toHaveCount(0)
  await dialog.getByRole('button', { name: '保存' }).click()
  await expect(dialog).toBeHidden()
  expect(requests).toEqual([mirror, { source: 'github', mode: 'full' }])
})

test('关于页从清单镜像切换为下载实际使用的镜像', async ({ page }) => {
  let active = false
  await page.route('**/hub/**', route => route.fulfill({ status: 503, body: '' }))
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/update') return route.fulfill({ json: {
      hasUpdate: true, canSelfUpdate: true, latestVersion: '261231', mirrorHost: 'gh-proxy.com'
    } })
    if (path === '/api/update/stage') active = true
    if (path === '/api/update/progress' && active) return route.fulfill({ json: {
      active: true, phase: 'downloading', mirrorHost: 'ghproxy.net', percent: 42
    } })
    return route.fulfill({ json: {} })
  })
  await page.goto('/#/about')
  await expect(page.getByText('镜像 · gh-proxy.com')).toBeVisible()
  await page.getByText('立即更新', { exact: true }).click()
  await expect(page.getByText('镜像 · ghproxy.net')).toBeVisible()
  await expect(page.getByText('镜像 · gh-proxy.com')).toBeHidden()
})

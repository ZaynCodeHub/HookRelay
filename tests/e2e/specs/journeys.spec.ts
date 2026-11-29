import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'

test('registers, verifies email, publishes with an API key and opens the stored event', async ({ page }) => {
  const email = `test-${randomUUID()}@example.test`
  const password = 'Playwright-test-passphrase_2026!'
  await page.goto('/register')
  await page.getByLabel('Display name').fill('Playwright Operator')
  await page.getByLabel('Email', { exact: true }).fill(email)
  await page.getByLabel('Password', { exact: true }).fill(password)
  await Promise.all([
    page.waitForResponse(response => response.url().endsWith('/api/v1/auth/register') && response.status() === 202),
    page.getByRole('button', { name: 'Create account', exact: true }).click(),
  ])

  const captured = await page.request.get('/api/v1/development/mail', { params: { email } })
  expect(captured.ok()).toBeTruthy()
  const mail = await captured.json() as { kind: string; url: string }[]
  const verification = new URL(mail.find(message => message.kind === 'verify-email')!.url)
  const verified = page.waitForResponse(response => response.url().endsWith('/api/v1/auth/verify-email'))
  await page.goto(verification.pathname + verification.search)
  await page.getByRole('button', { name: 'Verify email', exact: true }).click()
  expect((await verified).status()).toBe(204)

  await page.goto('/login')
  await page.getByLabel('Email', { exact: true }).fill(email)
  await page.getByLabel('Password', { exact: true }).fill(password)
  const login = page.waitForResponse(response => response.url().endsWith('/api/v1/auth/login'))
  await page.getByRole('button', { name: 'Sign in', exact: true }).click()
  expect((await login).status()).toBe(200)

  const csrf = await page.request.get('/api/v1/auth/csrf')
  const headers = { 'X-CSRF-Token': (await csrf.json()).token as string }
  const organization = await page.request.post('/api/v1/organizations', { headers, data: { name: 'Browser verification' } })
  expect(organization.status()).toBe(201)
  const orgPath = `/api/v1/organizations/${(await organization.json()).id}`
  await page.goto('/applications')
  await page.getByRole('button', { name: 'New application', exact: true }).click()
  await page.getByLabel('Name', { exact: true }).fill('Checkout publisher')
  await page.getByRole('button', { name: 'Create application', exact: true }).click()
  await expect(page.getByText('Checkout publisher', { exact: true })).toBeVisible()

  const applications = await page.request.get(`${orgPath}/applications`)
  expect(applications.ok()).toBeTruthy()
  const applicationId = (await applications.json()).items.find((app: { name: string }) => app.name === 'Checkout publisher').id
  const apiKey = await page.request.post(`${orgPath}/api-keys`, {
    headers, data: { name: 'Playwright publisher', applicationId },
  })
  expect(apiKey.status()).toBe(201)
  const activitySocket = page.waitForEvent('websocket', { predicate: socket => socket.url().includes('/hubs/activity?') })
  await page.goto('/events')
  const socket = await activitySocket
  const update = socket.waitForEvent('framereceived', {
    predicate: frame => frame.payload.toString().includes('"target":"changed"'),
    timeout: 9000,
  })

  const published = await page.request.post('/api/v1/events', {
    headers: { Authorization: `Bearer ${(await apiKey.json()).secret}`, 'Idempotency-Key': randomUUID() },
    data: { type: 'order.created', data: { order_id: 'ORD-PLAYWRIGHT' } },
  })
  expect(published.status()).toBe(202)
  const result = await published.json()

  await update
  await expect(page.getByText('order.created', { exact: true })).toBeVisible({ timeout: 9000 })
  await page.goto(`/events/${result.eventId}`)
  await expect(page.getByText(/ORD-PLAYWRIGHT/)).toBeVisible()
})

test('controlled receiver fails, retries, and delivers after recovery', async ({ page }) => {
  await page.goto('/demo')
  await page.getByRole('button', { name: 'Start demo session' }).click()
  const receiver = page.getByRole('combobox', { name: 'Warehouse response' })
  await expect(receiver).toHaveValue('success')
  await receiver.selectOption('temporary')
  await expect(receiver).toHaveValue('temporary')
  await page.getByRole('button', { name: 'Publish event', exact: true }).click()
  const warehouse = page.locator('article').filter({ has: page.getByRole('heading', { name: 'Warehouse', exact: true }) })
  await expect(warehouse.getByText('HTTP 503', { exact: true }).first()).toBeVisible({ timeout: 25_000 })
  await receiver.selectOption('success')
  await expect(warehouse.getByText('Delivered', { exact: true })).toBeVisible({ timeout: 35_000 })
  await expect(warehouse.getByText('HTTP 200', { exact: true })).toBeVisible()
})

test('replays a failed delivery in the labeled sample workspace', async ({ page }) => {
  await page.goto('/events/evt_8b72aefe')
  await expect(page.getByRole('heading', { name: 'payment.failed', exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'Replay failed deliveries' }).click()
  const confirmation = page.getByRole('dialog', { name: 'Replay deliveries?' })
  await expect(confirmation).toBeVisible()
  await confirmation.getByRole('button', { name: 'Replay 1 delivery', exact: true }).click()
  await expect(page.getByText('Failed deliveries queued for replay.')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Replay failed deliveries' })).toHaveCount(0)
})

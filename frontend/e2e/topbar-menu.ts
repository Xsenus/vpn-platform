import type { Page } from '@playwright/test'

export async function openTopbarMenu(page: Page) {
  const menu = page.getByRole('button', { name: 'Меню', exact: true })
  if (await menu.isVisible() && await menu.getAttribute('aria-expanded') === 'false') {
    await menu.click()
  }
}

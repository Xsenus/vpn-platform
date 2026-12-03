export type TelegramWebApp = {
  initData: string
  ready: () => void
  expand: () => void
  openInvoice?: (url: string, callback: (status: string) => void) => void
}

export function isTelegramMiniAppPath(path: string): boolean {
  return path === '/telegram' || path === '/telegram/'
}

function readWebApp(): TelegramWebApp | undefined {
  return (window as Window & { Telegram?: { WebApp?: TelegramWebApp } }).Telegram?.WebApp
}

let sdkLoad: Promise<TelegramWebApp> | undefined

export function loadTelegramWebApp(): Promise<TelegramWebApp> {
  const app = readWebApp()
  if (app) return Promise.resolve(app)
  if (sdkLoad) return sdkLoad

  const pending = new Promise<TelegramWebApp>((resolve, reject) => {
    const script = document.createElement('script')
    script.src = 'https://telegram.org/js/telegram-web-app.js'
    script.async = true
    const fail = () => {
      window.clearTimeout(timeout)
      script.remove()
      reject(new Error('Не удалось загрузить Telegram. Закройте приложение и откройте его снова из бота.'))
    }
    const timeout = window.setTimeout(fail, 8000)
    script.addEventListener('load', () => {
      window.clearTimeout(timeout)
      const loaded = readWebApp()
      if (loaded) resolve(loaded)
      else fail()
    }, { once: true })
    script.addEventListener('error', fail, { once: true })
    document.head.append(script)
  })
  sdkLoad = pending.catch(error => {
    sdkLoad = undefined
    throw error
  })
  return sdkLoad
}

export function telegramAdminUrl(configuredUrl: string | undefined): string | undefined {
  if (!configuredUrl) return undefined
  try {
    const url = new URL(configuredUrl)
    if (url.protocol === 'https:' && !url.username && !url.password) return url.href
  } catch {
    // An invalid deployment setting has no visible admin entry.
  }
  return undefined
}

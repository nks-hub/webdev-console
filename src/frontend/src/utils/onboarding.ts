// The onboarding wizard is mounted once in App.vue; other pages ask it to
// reopen through this window event instead of holding a component ref.
export const OPEN_ONBOARDING_EVENT = 'wdc:open-onboarding'

export function requestOnboarding(): void {
  window.dispatchEvent(new CustomEvent(OPEN_ONBOARDING_EVENT))
}

export const ONBOARDING_COMPLETED_KEY = 'wdc.onboarding.completed'
export const ONBOARDING_DONT_SHOW_KEY = 'wdc.onboarding.dontShowAgain'

/** Lets the wizard open by itself again on the next load, as on a new install. */
export function resetOnboarding(): void {
  localStorage.removeItem(ONBOARDING_COMPLETED_KEY)
  localStorage.removeItem(ONBOARDING_DONT_SHOW_KEY)
}

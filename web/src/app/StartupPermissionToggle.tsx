import {ActionList} from '@primer/react'
import {request, send} from '../api/client'
import {useLanguage} from '../i18n'
import {useResource, useTask} from '../ui/async'
import styles from './shell.module.css'

interface StartupConfig {
  requestPermissionsOnFirstLaunch: boolean
  revision: number
}

export function StartupPermissionToggle() {
  const {t, errorText} = useLanguage()
  const config = useResource('startup-config', signal => request<StartupConfig>('/config', {signal}))
  const change = useTask()
  const value = config.data
  const checked = value?.requestPermissionsOnFirstLaunch
  const error = change.error ?? config.error

  return <ActionList.Item role="menuitemcheckbox" aria-checked={checked ?? 'mixed'}
    loading={config.pending || change.busy} onSelect={event => {
      event.preventDefault()
      if (!value) {
        config.refresh()
        return
      }
      void change.run(async signal => {
        try {
          await send<StartupConfig>('/config', 'PUT', {
            requestPermissionsOnFirstLaunch: !value.requestPermissionsOnFirstLaunch,
            revision: value.revision,
          }, {signal})
        } finally {
          if (!signal.aborted) config.refresh()
        }
      })
    }}>
    {t('startupPermissions')}
    <ActionList.Description variant="block">
      {error ? <span role="alert">{errorText(error)}</span> : t('startupPermissionsHint')}
    </ActionList.Description>
    {checked !== undefined && <ActionList.TrailingVisual>
      <span aria-hidden="true" className={styles.permissionSwitch} data-checked={checked} />
    </ActionList.TrailingVisual>}
  </ActionList.Item>
}

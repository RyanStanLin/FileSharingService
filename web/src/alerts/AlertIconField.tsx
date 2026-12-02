import {useRef, useState} from 'react'
import {Button, FormControl, Select, Stack} from '@primer/react'
import {UploadIcon} from '@primer/octicons-react'
import {alertIconUploadLimit, alertIconUrl, readAlertIcons, uploadAlertIcon, type AlertIcon} from '../api/alerts'
import {ApiError} from '../api/client'
import {useLanguage} from '../i18n'
import {ErrorText} from '../ui/Feedback'
import {useResource, useTask} from '../ui/async'
import styles from './composer.module.css'

export function AlertIconField({iconId, supported, change}: {
  iconId?: string
  supported: boolean
  change: (id?: string) => void
}) {
  const {t} = useLanguage()
  const library = useResource(supported ? 'alert-icons' : null, readAlertIcons)
  const transfer = useTask()
  const input = useRef<HTMLInputElement>(null)
  const [uploaded, setUploaded] = useState<AlertIcon>()
  const items = library.data ?? []
  const options = uploaded && !items.some(item => item.id === uploaded.id) ? [uploaded, ...items] : items
  const selected = options.find(item => item.id === iconId)
  const missing = iconId && !selected && !library.pending

  function upload(file: File) {
    void transfer.run(async signal => {
      if (file.size > alertIconUploadLimit) throw new ApiError(413, 'alert_icon_too_large')
      const name = file.name.replace(/\.png$/i, '').trim().slice(0, 80).trim() || t('alertCustomIcon')
      const icon = await uploadAlertIcon(name, file, signal)
      if (signal.aborted) return
      setUploaded(icon)
      change(icon.id)
      library.refresh()
    })
  }

  return <Stack align="end" direction="horizontal" wrap="wrap" gap="condensed">
    <FormControl className={styles.iconSelect}>
      <FormControl.Label>{t('alertIcon')}</FormControl.Label>
      <Select size="medium" block value={iconId ?? ''} disabled={transfer.busy || (!supported && !iconId)}
        onChange={event => change(event.target.value || undefined)}>
        <Select.Option value="">{t('alertDefaultIcon')}</Select.Option>
        {iconId && !selected && <Select.Option value={iconId} disabled>
          {t(library.pending ? 'loading' : 'alertIconUnavailable')}
        </Select.Option>}
        {options.map(item => <Select.Option key={item.id} value={item.id}>{item.name}</Select.Option>)}
      </Select>
    </FormControl>
    {selected && <img className={styles.iconPreview} src={alertIconUrl(selected.id)} alt="" width={32} height={32} />}
    {supported && <>
      <Button size="medium" type="button" leadingVisual={UploadIcon} loading={transfer.busy}
        onClick={() => input.current?.click()}>{t('alertUploadIcon')}</Button>
      <input ref={input} type="file" accept="image/png,.png" hidden onChange={event => {
        const file = event.currentTarget.files?.[0]
        event.currentTarget.value = ''
        if (file) upload(file)
      }} />
    </>}
    <div className={styles.iconNote}>
      {t(!supported ? 'alertIconAgentUpdate' : missing ? 'alertIconReselect' : 'alertIconRequirements')}
      <ErrorText error={transfer.error ?? library.error} />
      {library.error != null && <Button size="medium" type="button" onClick={library.refresh}>{t('retry')}</Button>}
    </div>
  </Stack>
}

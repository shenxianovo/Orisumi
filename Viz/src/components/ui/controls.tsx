// Every UI SDK import outside the calendar primitive goes through this file, so a beta upgrade changes one place.
import { SegmentedControl, SegmentedControlIndicator, SegmentedControlItem } from "@ui-sdk/react/segmented-control"
import { Switch, SwitchThumb } from "@ui-sdk/react/switch"
import { Toggle } from "@ui-sdk/react/toggle"

export function Choice<T extends string>({
  label,
  value,
  options,
  onChange,
}: {
  label: string
  value: T
  options: { value: T; label: string }[]
  onChange: (value: T) => void
}) {
  return (
    <SegmentedControl aria-label={label} value={value} onValueChange={(v) => v !== null && onChange(v as T)}
      className="relative isolate inline-flex flex-wrap rounded-control bg-well p-0.5 text-sm">
      <SegmentedControlIndicator className="absolute -z-10 rounded-control bg-surface transition-[top,left,width,height] duration-160 ease-out not-data-visible:hidden top-(--segmented-control-indicator-top) left-(--segmented-control-indicator-left) w-(--segmented-control-indicator-width) h-(--segmented-control-indicator-height)" />
      {options.map((o) => (
        <SegmentedControlItem key={o.value} value={o.value}
          className="rounded-control px-2.5 py-1 text-muted hover:text-ink data-checked:text-ink">
          {o.label}
        </SegmentedControlItem>
      ))}
    </SegmentedControl>
  )
}

export function Pressable({ label, title, pressed, onChange }: {
  label: string; title?: string; pressed: boolean; onChange: (pressed: boolean) => void
}) {
  return (
    <Toggle pressed={pressed} onPressedChange={onChange} title={title}
      className="press rounded-control px-3 py-1 text-sm text-muted line-through decoration-1 data-pressed:bg-well data-pressed:text-ink data-pressed:no-underline">
      {label}
    </Toggle>
  )
}

export function Flag({ label, checked, onChange }: { label: string; checked: boolean; onChange: (checked: boolean) => void }) {
  return (
    <label className="inline-flex items-center gap-2 text-sm text-muted">
      <Switch checked={checked} onCheckedChange={onChange}
        className="relative h-5 w-9 rounded-full bg-level-1 data-checked:bg-accent">
        <SwitchThumb className="block size-4 translate-x-0.5 rounded-full bg-surface transition-transform data-checked:translate-x-4.5" />
      </Switch>
      {label}
    </label>
  )
}

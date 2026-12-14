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
      className="relative isolate inline-flex rounded-md bg-stone-100 p-0.5 text-sm">
      <SegmentedControlIndicator className="absolute -z-10 rounded bg-white shadow-sm transition-[top,left,width,height] duration-200 not-data-visible:hidden top-(--segmented-control-indicator-top) left-(--segmented-control-indicator-left) w-(--segmented-control-indicator-width) h-(--segmented-control-indicator-height)" />
      {options.map((o) => (
        <SegmentedControlItem key={o.value} value={o.value}
          className="rounded px-2.5 py-1 text-stone-500 data-checked:text-stone-950">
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
      className="rounded-md border border-dashed border-stone-300 px-2.5 py-1 text-sm text-stone-400 data-pressed:border-solid data-pressed:border-stone-900 data-pressed:bg-stone-900 data-pressed:text-white">
      {label}
    </Toggle>
  )
}

export function Flag({ label, checked, onChange }: { label: string; checked: boolean; onChange: (checked: boolean) => void }) {
  return (
    <label className="inline-flex items-center gap-2 text-sm text-stone-600">
      <Switch checked={checked} onCheckedChange={onChange}
        className="relative h-5 w-9 rounded-full bg-stone-300 data-checked:bg-stone-800">
        <SwitchThumb className="block size-4 translate-x-0.5 rounded-full bg-white transition-transform data-checked:translate-x-4.5" />
      </Switch>
      {label}
    </label>
  )
}

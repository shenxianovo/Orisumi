// Every UI SDK import goes through this file, so a beta upgrade changes one place.
import { SegmentedControl, SegmentedControlIndicator, SegmentedControlItem } from "@ui-sdk/react/segmented-control"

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

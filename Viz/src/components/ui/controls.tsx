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
      className="relative -ml-2 flex gap-1 text-sm">
      <SegmentedControlIndicator className="absolute h-[3px] bg-ink transition-[left,width] duration-160 ease-out not-data-visible:hidden top-[calc(var(--segmented-control-indicator-top)+var(--segmented-control-indicator-height)-3px)] left-(--segmented-control-indicator-left) w-(--segmented-control-indicator-width)" />
      {options.map((o) => (
        <SegmentedControlItem key={o.value} value={o.value} className="mark px-2 pt-1 pb-1.75 text-muted data-checked:font-semibold data-checked:text-ink">
          {o.label}
        </SegmentedControlItem>
      ))}
    </SegmentedControl>
  )
}

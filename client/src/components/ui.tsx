// Shared HeroUI v3 primitives. Keep native window and remote-session event hooks
// at the call site; the library owns control rendering, keyboard input and states.
import {
  Button as HeroButton,
  Card,
  ListBox,
  Select,
  Switch,
  ToggleButton,
  ToggleButtonGroup,
  type ButtonProps as HeroButtonProps,
} from "@heroui/react";
import type { MouseEventHandler, PointerEventHandler, ReactNode } from "react";

export { Avatar, Card, Input, Spinner, Surface, TextArea } from "@heroui/react";

type ButtonProps = Omit<HeroButtonProps, "className"> & {
  className?: string;
  disabled?: boolean;
  title?: string;
  onMouseDown?: MouseEventHandler<HTMLButtonElement>;
  onPointerDown?: PointerEventHandler<HTMLButtonElement>;
  onAuxClick?: MouseEventHandler<HTMLButtonElement>;
};

export function Button({ className = "", disabled, variant, size = "sm", title, onMouseDown, onPointerDown, onAuxClick, ...props }: ButtonProps) {
  const active = /(?:^|\s)(?:active|on)(?:\s|$)/.test(className) || props["aria-pressed"] === true
    || props["aria-current"] === "page";
  const appearance = variant ?? (/\bprimary-btn\b|\baccent\b/.test(className) ? "primary"
    : /\bdanger-btn\b/.test(className) ? "danger"
    : /\bdanger\b/.test(className) ? "danger-soft"
    : active ? "secondary" : /\bchip-btn\b|\bghost-btn\b/.test(className) ? "outline" : "ghost");
  const iconOnly = props.isIconOnly ?? /\b(?:icon-btn|dd-icon|tab-add|tab-close|win-btn|title-btn|icon)\b/.test(className);
  return <HeroButton {...props} className={className} variant={appearance} size={size}
    type={props.type ?? "button"} isDisabled={disabled ?? props.isDisabled} isIconOnly={iconOnly}
    aria-label={props["aria-label"] ?? (iconOnly ? title : undefined)}
    render={(domProps) => <button {...domProps} title={title}
      onMouseDown={(event) => { domProps.onMouseDown?.(event); onMouseDown?.(event); }}
      onPointerDown={(event) => { domProps.onPointerDown?.(event); onPointerDown?.(event); }}
      onAuxClick={(event) => { domProps.onAuxClick?.(event); onAuxClick?.(event); }} />}
    preventFocusOnPress={props.preventFocusOnPress ?? /\b(?:win-btn|tab-add|tab-close)\b/.test(className)} />;
}

export function Toggle({ checked, disabled, label, onChange, id }: {
  checked: boolean; disabled?: boolean; label: string; onChange: (value: boolean) => void; id?: string;
}) {
  return <Switch id={id} aria-label={label} size="sm" isSelected={checked} isDisabled={disabled} onChange={onChange}>
    <Switch.Content>
      <Switch.Control><Switch.Thumb /></Switch.Control>
    </Switch.Content>
  </Switch>;
}

export function ChoiceGroup<T extends string>({ value, onChange, label, options, className = "", disabled }: {
  value: T; onChange: (value: T) => void; label: string; disabled?: boolean; className?: string;
  options: { value: T; label: ReactNode; title?: string; disabled?: boolean }[];
}) {
  return <ToggleButtonGroup aria-label={label} className={`choice-group ${className}`} size="sm"
    selectionMode="single" disallowEmptySelection selectedKeys={[value]} isDisabled={disabled}
    onSelectionChange={(keys) => {
      const selected = options.find((option) => keys.has(option.value));
      if (selected && !selected.disabled && selected.value !== value) onChange(selected.value);
    }}>
    {options.map((option) => <ToggleButton key={option.value} id={option.value}
      isDisabled={option.disabled} render={(props) => <button {...props} title={option.title} />}>{option.label}</ToggleButton>)}
  </ToggleButtonGroup>;
}

export function SelectField<T extends string>({ value, onChange, label, options, disabled }: {
  value: T; onChange: (value: T) => void; label: string; options: { value: T; label: string }[]; disabled?: boolean;
}) {
  return <Select aria-label={label} selectedKey={value} className="settings-select" isDisabled={disabled}
    onSelectionChange={(key) => {
      const selected = options.find((option) => option.value === key);
      if (selected) onChange(selected.value);
    }}>
    <Select.Trigger><Select.Value /><Select.Indicator /></Select.Trigger>
    <Select.Popover data-native-overlay><ListBox>
      {options.map((option) => <ListBox.Item key={option.value} id={option.value} textValue={option.label}>
        {option.label}<ListBox.ItemIndicator />
      </ListBox.Item>)}
    </ListBox></Select.Popover>
  </Select>;
}

export function SettingsSection({ title, description, children, wide = false }: {
  title: string; description?: string; children: ReactNode; wide?: boolean;
}) {
  return <Card className={`settings-section ${wide ? "settings-section-wide" : ""}`}>
    <Card.Header>
      <Card.Title render={(props) => <h2 {...props} />}>{title}</Card.Title>
      {description && <Card.Description>{description}</Card.Description>}
    </Card.Header>
    <Card.Content className="settings-section-content">{children}</Card.Content>
  </Card>;
}

import { useId } from "react";

interface LiveSwitchProps {
  label: string;
  checked: boolean;
  onChange: (checked: boolean) => void;
}

export function LiveSwitch({ label, checked, onChange }: LiveSwitchProps) {
  const id = useId();
  return (
    <div className="live-switch">
      <span className="live-switch__label" id={id}>
        {label}
      </span>
      <button
        type="button"
        className={`live-switch__control${checked ? " live-switch__control--on" : ""}`}
        role="switch"
        aria-checked={checked}
        aria-labelledby={id}
        onClick={() => onChange(!checked)}
      >
        <span className="live-switch__track" aria-hidden="true">
          <span className="live-switch__thumb" />
        </span>
      </button>
    </div>
  );
}

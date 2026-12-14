import type { ReactNode } from "react";
import { PersistentDetails } from "../PersistentDetails";

export function ArrDetailDisclosure({
  title,
  defaultOpen,
  children,
}: {
  title: ReactNode;
  defaultOpen: boolean;
  children: ReactNode;
}) {
  return (
    <PersistentDetails
      className="arr-detail-disclosure"
      defaultOpen={defaultOpen}
    >
      <summary className="result-disclosure">
        <span className="result-disclosure__chevron" aria-hidden="true" />
        <span>{title}</span>
      </summary>
      <div className="arr-detail-disclosure__body">{children}</div>
    </PersistentDetails>
  );
}

import { resolveToken } from "../../api/client";
import type { JSX, MouseEvent } from "react";

interface ArrExternalLinkProps {
  readonly href: string | null;
  readonly instanceLabel: string;
}

/** Shared "Open in *Arr" action link for detail modals. */
export function ArrExternalLink({
  href,
  instanceLabel,
}: ArrExternalLinkProps): JSX.Element | null {
  if (!href) {
    return null;
  }
  const openAuthenticated = async (event: MouseEvent<HTMLAnchorElement>) => {
    const token = resolveToken();
    if (!token) return;
    event.preventDefault();
    const target = window.open("", "_blank");
    if (!target) return;
    target.opener = null;
    try {
      const response = await fetch(href, {
        credentials: "include",
        headers: {
          Authorization: `Bearer ${token}`,
          "X-Requested-With": "XMLHttpRequest",
        },
      });
      const result = response.ok
        ? ((await response.json()) as { url?: string })
        : null;
      if (result?.url) target.location.assign(result.url);
      else target.close();
    } catch {
      target.close();
    }
  };
  return (
    <a
      className="btn small outline arr-detail-overview__action"
      href={href}
      target="_blank"
      rel="noreferrer"
      onClick={openAuthenticated}
    >
      Open in {instanceLabel}
    </a>
  );
}

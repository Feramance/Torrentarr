import type { ReactNode } from "react";
import logoUrl from "../icons/logov2-clean.svg";

export function AuthCard({ children }: { children: ReactNode }) {
  return (
    <main className="login-page">
      <div className="login-card">
        <img className="login-logo" src={logoUrl} alt="" />
        <h1 className="login-title">Torrentarr</h1>
        {children}
      </div>
    </main>
  );
}

export function AuthFormError({ children }: { children: ReactNode }) {
  return (
    <p className="login-error" role="alert">
      {children}
    </p>
  );
}

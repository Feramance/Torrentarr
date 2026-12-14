import { AuthCard, AuthFormError } from "./components/AuthCard";
import React, { useCallback, useEffect, useState, type JSX } from "react";
import {
  getMeta,
  getSession,
  logout,
  setCookieSessionMode,
} from "./api/client";
import type { MetaResponse } from "./api/types";
import { LoginPage } from "./pages/LoginPage";

class ErrorBoundary extends React.Component<
  { children: React.ReactNode },
  { hasError: boolean; error: Error | null }
> {
  constructor(props: { children: React.ReactNode }) {
    super(props);
    this.state = { hasError: false, error: null };
  }

  static getDerivedStateFromError(error: Error) {
    return { hasError: true, error };
  }

  render() {
    if (this.state.hasError) {
      return (
        <AuthCard>
          <p className="login-subtitle">Something went wrong</p>
          <AuthFormError>{this.state.error?.message}</AuthFormError>
          <button
            type="button"
            onClick={() => window.location.reload()}
            className="btn primary login-submit"
          >
            Reload page
          </button>
        </AuthCard>
      );
    }
    return this.props.children;
  }
}

type AuthState = "loading" | "authenticated" | "unauthenticated" | "error";

interface AuthInfo {
  authRequired: boolean;
  localAuthEnabled: boolean;
  oidcEnabled: boolean;
  setupRequired: boolean;
}

function authInfoFromMeta(meta: MetaResponse): AuthInfo {
  return {
    authRequired: Boolean(meta.auth_required),
    localAuthEnabled: Boolean(meta.local_auth_enabled),
    oidcEnabled: Boolean(meta.oidc_enabled),
    setupRequired: Boolean(meta.setup_required),
  };
}

function AuthGate({
  children,
}: {
  children: (
    authRequired: boolean,
    onSignOut: () => void,
    initialMeta: MetaResponse | null,
  ) => React.ReactNode;
}): JSX.Element {
  const [authState, setAuthState] = useState<AuthState>("loading");
  const [authInfo, setAuthInfo] = useState<AuthInfo>({
    authRequired: false,
    localAuthEnabled: false,
    oidcEnabled: false,
    setupRequired: false,
  });
  const [authBootstrapError, setAuthBootstrapError] = useState<string | null>(
    null,
  );
  const [initialMeta, setInitialMeta] = useState<MetaResponse | null>(null);

  const checkAuth = useCallback(async () => {
    setAuthBootstrapError(null);
    setAuthState("loading");
    setInitialMeta(null);

    try {
      const meta = await getMeta();
      setInitialMeta(meta);
      const info = authInfoFromMeta(meta);
      setAuthInfo(info);
      setCookieSessionMode(
        info.authRequired && (info.localAuthEnabled || info.oidcEnabled),
      );
      const authenticated = !info.authRequired || (await getSession());
      setAuthState(authenticated ? "authenticated" : "unauthenticated");
    } catch (error) {
      const detail =
        error instanceof Error && error.message.trim().length > 0
          ? error.message
          : "Unable to reach Torrentarr backend";
      setAuthBootstrapError(detail);
      setAuthState("error");
    }
  }, []);

  useEffect(() => {
    // Defer so the effect body does not synchronously trigger setState (react-hooks/set-state-in-effect).
    const id = window.setTimeout(() => {
      void checkAuth();
    }, 0);
    return () => window.clearTimeout(id);
  }, [checkAuth]);

  const handleSignOut = useCallback(async () => {
    try {
      await logout();
      setInitialMeta(null);
      setAuthState("unauthenticated");
    } catch (error) {
      setAuthBootstrapError(
        error instanceof Error ? error.message : "Could not sign out.",
      );
      setAuthState("error");
    }
  }, []);

  const handleLoginSuccess = checkAuth;

  if (authState === "loading") {
    return (
      <div className="login-page" role="status" aria-label="Loading Torrentarr">
        <span className="spinner" aria-hidden="true" />
      </div>
    );
  }

  if (authState === "unauthenticated") {
    return (
      <LoginPage
        onSuccess={() => void handleLoginSuccess()}
        localAuthEnabled={authInfo.localAuthEnabled}
        oidcEnabled={authInfo.oidcEnabled}
        setupRequired={authInfo.setupRequired}
      />
    );
  }

  if (authState === "error") {
    return (
      <AuthCard>
        <p className="login-subtitle">Unable to reach backend</p>
        <AuthFormError>
          {authBootstrapError ?? "Failed to load authentication state."}
        </AuthFormError>
        <button
          className="btn primary login-submit"
          type="button"
          onClick={() => void checkAuth()}
        >
          Retry
        </button>
      </AuthCard>
    );
  }

  return <>{children(authInfo.authRequired, handleSignOut, initialMeta)}</>;
}

export { AuthGate, ErrorBoundary };

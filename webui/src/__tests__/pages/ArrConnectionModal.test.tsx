import { expect, it, vi } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { FieldGroup } from "../../pages/config/configFieldComponents";
import { ArrInstanceModal } from "../../pages/config/configModals";
import { WebUIProvider } from "../../context/WebUIContext";
import { ToastProvider } from "../../context/ToastContext";
import * as api from "../../api/client";
vi.mock("../../api/client", async (original) => ({
  ...(await original<typeof import("../../api/client")>()),
  getConfig: vi.fn(async () => ({ WebUI: { Theme: "Dark", LiveArr: false } })),
  watchConfiguration: vi.fn(
    (_receive, signal: AbortSignal) =>
      new Promise<void>((resolve) =>
        signal.addEventListener("abort", () => resolve(), { once: true }),
      ),
  ),
  testArrConnection: vi.fn(),
  getArrRejectionRules: vi.fn(async () => ({ version: null, options: [] })),
}));

// The regression concerns modal save orchestration, not the hundreds of generated field controls.
vi.mock("../../pages/config/configFieldComponents", async (original) => ({
  ...(await original<
    typeof import("../../pages/config/configFieldComponents")
  >()),
  FieldGroup: vi.fn(() => null),
}));

it.each([
  { apiKey: "[redacted]", name: "Radarr-new" },
  { apiKey: "new-secret", name: "Radarr.legacy" },
])(
  "tests edited TLS and URI for $name before saving",
  async ({ apiKey, name }) => {
    vi.mocked(api.testArrConnection).mockResolvedValue({
      success: true,
      message: "ok",
    });
    const save = vi.fn(async () => true);
    render(
      <ToastProvider>
        <WebUIProvider>
          <ArrInstanceModal
            keyName={name}
            diskKey="Radarr-old"
            state={{
              Managed: true,
              URI: "https://edited.local",
              APIKey: apiKey,
              SkipTLSVerify: true,
            }}
            onChange={vi.fn()}
            onRename={vi.fn()}
            onClose={vi.fn()}
            onSave={save}
            overlapWarnings={[]}
          />
        </WebUIProvider>
      </ToastProvider>,
    );
    const saveButton = screen.getByRole("button", {
      name: "Save",
      exact: true,
    });
    await waitFor(() => expect(saveButton).toBeEnabled());
    fireEvent.click(saveButton);
    await waitFor(() => expect(save).toHaveBeenCalled());
    expect(api.testArrConnection).toHaveBeenLastCalledWith({
      arrType: "radarr",
      uri: "https://edited.local",
      skipTlsVerify: true,
      ...(apiKey === "[redacted]" ? { instanceKey: "Radarr-old" } : { apiKey }),
    });
  },
);

it("discards a late rejection catalogue after the connection identity changes", async () => {
  vi.mocked(api.testArrConnection).mockResolvedValue({
    success: true,
    message: "ok",
  });
  const request = vi.mocked(api.getArrRejectionRules);
  request.mockClear();
  let finishOld!: (result: api.ArrRejectionRulesResponse) => void;
  request.mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        finishOld = resolve;
      }),
  );
  request.mockResolvedValueOnce({
    version: "7.1.2.11103",
    options: [{ id: "arr-rule:sample", label: "Sample" }],
  });
  const props = {
    keyName: "Radarr-test",
    diskKey: "Radarr-test",
    onChange: vi.fn(),
    onRename: vi.fn(),
    onClose: vi.fn(),
    onSave: vi.fn(async () => true),
    overlapWarnings: [],
  };
  function editor(uri: string) {
    return (
      <ToastProvider>
        <WebUIProvider>
          <ArrInstanceModal
            {...props}
            state={{ Managed: true, URI: uri, APIKey: "key" }}
          />
        </WebUIProvider>
      </ToastProvider>
    );
  }
  const fields = vi.mocked(FieldGroup);
  const currentRule = () =>
    fields.mock.calls
      .map(([group]) =>
        group.fields.find((field) => field.ruleOptions !== undefined),
      )
      .filter(Boolean)
      .at(-1);
  const view = render(editor("https://old.local"));
  await waitFor(() => expect(request).toHaveBeenCalledTimes(1));
  const staleSignal = request.mock.calls[0][1];
  fields.mockClear();
  view.rerender(editor("https://new.local"));
  expect(staleSignal?.aborted).toBe(true);
  expect(currentRule()?.ruleOptions).toEqual([]);
  await waitFor(() => expect(currentRule()?.ruleVersion).toBe("7.1.2.11103"));
  finishOld({
    version: "3.2.2.5080",
    options: [{ id: "arr-rule:quality-upgrade", label: "Old wording" }],
  });
  await Promise.resolve();
  expect(currentRule()?.ruleVersion).toBe("7.1.2.11103");
  expect(currentRule()?.ruleOptions).toEqual([
    { id: "arr-rule:sample", label: "Sample" },
  ]);
});

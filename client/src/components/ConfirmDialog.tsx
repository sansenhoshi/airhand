// HeroUI handles focus containment, Escape, accessible headings and restoration.
import { AlertDialog } from "@heroui/react";
import { useSyncExternalStore } from "react";
import { quit } from "../lib/actions";
import { confirmations } from "../lib/confirmation";
import { useT } from "../lib/i18n";
import { store, useStore } from "../lib/store";
import { Button } from "./ui";

export function ConfirmDialog() {
  const t = useT();
  const closing = useStore((s) => s.confirm);
  const action = useSyncExternalStore(confirmations.subscribe, confirmations.get, () => null);
  const cancel = () => closing ? store.setConfirm(null) : confirmations.answer(false);
  if (!closing && !action) return null;
  const title = closing ? t(`confirm.${closing.kind}.title`) : action!.title;
  const body = closing ? t(`confirm.${closing.kind}.body`, { n: closing.sessions }) : action!.description;
  const label = closing ? t(`confirm.${closing.kind}.ok`) : action!.confirmLabel;
  return <AlertDialog.Backdrop isOpen onOpenChange={(open) => { if (!open) cancel(); }}
    className="modal-backdrop" isDismissable isKeyboardDismissDisabled={false} data-native-overlay data-tauri-drag-region="false">
      <AlertDialog.Container>
        <AlertDialog.Dialog className="app-confirm-dialog">
          <AlertDialog.Header>
            <AlertDialog.Icon status="danger" />
            <AlertDialog.Heading>{title}</AlertDialog.Heading>
          </AlertDialog.Header>
          <AlertDialog.Body><p>{body}</p></AlertDialog.Body>
          <AlertDialog.Footer>
            <Button variant="tertiary" autoFocus onPress={cancel}>{t("confirm.cancel")}</Button>
            <Button variant="danger" onPress={() => {
              if (closing) void quit();
              else confirmations.answer(true);
            }}>{label}</Button>
          </AlertDialog.Footer>
        </AlertDialog.Dialog>
      </AlertDialog.Container>
  </AlertDialog.Backdrop>;
}

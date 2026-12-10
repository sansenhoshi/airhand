/** A connection invitation contains only the two user-shareable codes. Importing
 * never changes relay configuration, saved trust or starts a connection. */
export interface ConnectionShare {
  code: string;
  pairing: string | null;
}

export const MAX_SHARE_BYTES = 8192;

export function connectionShare(code: string, pairing: string | null): ConnectionShare {
  if (!/^[1-9]\d{5}$/.test(code) || (pairing !== null && !/^\d{6}$/.test(pairing))) throw new Error("invalidConnectionShare");
  return { code, pairing };
}

export function shareText(share: ConnectionShare): string {
  const params = new URLSearchParams({ code: share.code });
  if (share.pairing) params.set("pairing", share.pairing);
  return `airhand://connect?${params}`;
}

export function parseConnectionShare(text: string): ConnectionShare {
  if (text.length > MAX_SHARE_BYTES) throw new Error("invalidConnectionShare");
  let value = text.trim().replace(/^\uFEFF/, "");
  if (!value.startsWith("airhand://")) {
    const embedded = value.match(/airhand:\/\/connect(?:\?[^\s"'<>]+)?/);
    if (embedded) value = embedded[0];
  }
  if (value.startsWith("airhand://")) {
    const url = new URL(value);
    if (url.hostname !== "connect" || (url.pathname !== "" && url.pathname !== "/") || url.username || url.password || url.port || url.hash
      || url.searchParams.getAll("code").length !== 1 || url.searchParams.getAll("pairing").length > 1
      || [...url.searchParams.keys()].some((key) => key !== "code" && key !== "pairing")) throw new Error("invalidConnectionShare");
    return connectionShare(url.searchParams.get("code")!, url.searchParams.get("pairing"));
  }
  // Also accept an ordinary control code, or the two codes separated by spaces.
  if (!/^[\d\s-]+$/.test(value)) throw new Error("invalidConnectionShare");
  const digits = value.replace(/[\s-]/g, "");
  if (digits.length !== 6 && digits.length !== 12) throw new Error("invalidConnectionShare");
  return connectionShare(digits.slice(0, 6), digits.length === 12 ? digits.slice(6) : null);
}

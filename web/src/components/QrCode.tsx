import { useMemo } from "react";
import QRCode from "qrcode";

/**
 * KOD I as an inline SVG generated in the browser from the verification URL returned by the API (no third-party service, no data: URLs,
 * compatible with a strict Content-Security-Policy). The URL is always shown as text next to the code.
 */
export function QrCode({ value, label, size = 180 }: { value: string; label: string; size?: number }) {
  const qr = useMemo(() => QRCode.create(value, { errorCorrectionLevel: "M" }), [value]);
  const n = qr.modules.size;
  const quiet = 4;
  const total = n + quiet * 2;
  const path = useMemo(() => {
    let d = "";
    for (let y = 0; y < n; y++)
      for (let x = 0; x < n; x++) if (qr.modules.get(x, y)) d += `M${x + quiet} ${y + quiet}h1v1h-1z`;
    return d;
  }, [qr, n]);
  return (
    <figure className="qr">
      <svg role="img" aria-label={label} width={size} height={size} viewBox={`0 0 ${total} ${total}`} shapeRendering="crispEdges">
        <rect width={total} height={total} fill="#fff" />
        <path d={path} fill="#000" />
      </svg>
      <figcaption>
        <a href={value} target="_blank" rel="noopener noreferrer">
          {value}
        </a>
      </figcaption>
    </figure>
  );
}

// The toolbar icon follows the desktop apps: faded gray while disconnected, an orange dot when something needs
// attention. The dot sits in the upper right because Chrome draws the DEV badge over the lower half.
export type Health = "ok" | "attention" | "offline";

const sizes = [16, 32];
const titles = { ok: "", attention: "：有采集需要注意，点开查看", offline: "：未连接" };

async function draw(size: number, health: Health) {
  const response = await fetch(chrome.runtime.getURL(`icons/${size}.png`));
  const source = await createImageBitmap(await response.blob());
  const context = new OffscreenCanvas(size, size).getContext("2d")!;
  if (health === "offline") {
    context.filter = "grayscale(1)";
    context.globalAlpha = 0.55;
  }
  context.drawImage(source, 0, 0, size, size);
  if (health === "attention") {
    // A dark ring keeps the dot visible on light and dark toolbars.
    const radius = size * 3.5 / 16;
    for (const [r, color] of [[radius, "rgb(0 0 0 / 45%)"], [radius - size / 16, "#ff9500"]] as const) {
      context.beginPath();
      context.arc(size - radius, radius, r, 0, 2 * Math.PI);
      context.fillStyle = color;
      context.fill();
    }
  }
  return [size, context.getImageData(0, 0, size, size)] as const;
}

export async function showHealth(health: Health) {
  await chrome.action.setIcon({ imageData: Object.fromEntries(await Promise.all(sizes.map(size => draw(size, health)))) });
  await chrome.action.setTitle({ title: (chrome.runtime.getManifest().action?.default_title ?? "Orisumi") + titles[health] });
}

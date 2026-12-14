/** True when the text holds a control character (code below 32, or 127): such text is never accepted from the server as a name, link or path. */
export function hasControl(text: string): boolean {
  for (let i = 0; i < text.length; i++) {
    const code = text.charCodeAt(i);
    if (code < 32 || code === 127) return true;
  }
  return false;
}

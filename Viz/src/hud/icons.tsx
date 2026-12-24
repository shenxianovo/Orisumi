import type { ButtonHTMLAttributes } from "react"

// Drawn on a grid of sixteen, in the ink of the text beside them.
const shapes = {
  play: <path d="M4 2.5v11l9-5.5z" />,
  pause: <path d="M4 2.5h3v11H4zM9 2.5h3v11H9z" />,
  search: <path d="M7 1.5a5.5 5.5 0 1 0 3.3 9.9l3.1 3.1 1.1-1.1-3.1-3.1A5.5 5.5 0 0 0 7 1.5zm0 1.6a3.9 3.9 0 1 1 0 7.8 3.9 3.9 0 0 1 0-7.8z" />,
  sun: <path d="M8 4.6a3.4 3.4 0 1 0 0 6.8 3.4 3.4 0 0 0 0-6.8zM7.2.8h1.6v2.4H7.2zM7.2 12.8h1.6v2.4H7.2zM.8 7.2h2.4v1.6H.8zM12.8 7.2h2.4v1.6h-2.4zM2.3 3.4l1.1-1.1 1.7 1.7L4 5.1zM10.9 12l1.1-1.1 1.7 1.7-1.1 1.1zM2.3 12.6 4 10.9 5.1 12l-1.7 1.7zM10.9 4l1.7-1.7 1.1 1.1L12 5.1z" />,
  moon: <path d="M6.2 1.6a6.6 6.6 0 1 0 8.2 8.2A5.6 5.6 0 0 1 6.2 1.6z" />,
  sound: <path d="M1.5 5.5h2.7L8 2.3v11.4l-3.8-3.2H1.5zM9.6 6.4l1-1a3.6 3.6 0 0 1 0 5.1l-1-1a2.2 2.2 0 0 0 0-3.1zM11.5 4.5l1-1a6.4 6.4 0 0 1 0 9.1l-1-1a5 5 0 0 0 0-7.1z" />,
  mute: <path d="M1.5 5.5h2.7L8 2.3v11.4l-3.8-3.2H1.5zM10 6.5l1-1L12.5 7 14 5.5l1 1L13.5 8 15 9.5l-1 1L12.5 9 11 10.5l-1-1L11.5 8z" />,
  back: <path d="M10.6 2.2 4.8 8l5.8 5.8 1.2-1.2L7.2 8l4.6-4.6z" />,
  next: <path d="M5.4 2.2 11.2 8l-5.8 5.8-1.2-1.2L8.8 8 4.2 3.4z" />,
  again: <path d="M8 2.2a5.8 5.8 0 0 1 4.3 1.9V1.8h1.6v5.2H8.7V5.4h2.6A4.2 4.2 0 1 0 12.1 9h1.7A5.8 5.8 0 1 1 8 2.2z" />,
  close: <path d="M3.4 2.2 8 6.8l4.6-4.6 1.2 1.2L9.2 8l4.6 4.6-1.2 1.2L8 9.2l-4.6 4.6-1.2-1.2L6.8 8 2.2 3.4z" />,
}

export const IconButton = ({ icon, label, className = "p-2", ...rest }: { icon: keyof typeof shapes; label: string } & ButtonHTMLAttributes<HTMLButtonElement>) => (
  <button type="button" title={label} aria-label={label} className={`mark ${className}`} {...rest}><svg viewBox="0 0 16 16" className="size-4 fill-current" aria-hidden>{shapes[icon]}</svg></button>
)

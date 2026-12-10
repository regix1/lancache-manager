/** @type {import('tailwindcss').Config} */
export default {
  content: [
    "./index.html",
    "./src/**/*.{js,ts,jsx,tsx}",
  ],
  // Semantic icon color classes in styles/utilities/colors.css (@layer components) are assembled
  // dynamically via `icon-${level}` from statusVariant.ts; safelist every level so Tailwind's
  // content scanner keeps each rule even when no source file spells the class verbatim.
  safelist: [
    'icon-info',
    'icon-success',
    'icon-warning',
    'icon-error',
    'icon-neutral',
  ],
  theme: {
    extend: {
      colors: {
        gray: {
          900: '#111827',
          800: '#1f2937',
          700: '#374151',
          600: '#4b5563',
          500: '#6b7280',
          400: '#9ca3af',
          300: '#d1d5db',
        }
      },
      animation: {
        'pulse': 'pulse 2s cubic-bezier(0.4, 0, 0.6, 1) infinite',
      },
      ringWidth: {
        DEFAULT: '0px',
      },
      ringOffsetWidth: {
        DEFAULT: '0px',
      },
    },
  },
  plugins: [],
  corePlugins: {
    // Keep ring utilities available but set defaults to 0
  },
}
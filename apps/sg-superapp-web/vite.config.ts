import { defineConfig, loadEnv, type Plugin } from "vite";
import react from "@vitejs/plugin-react";

// CSP solo en build de produccion: el dev server de Vite inyecta un script inline (HMR/react-refresh)
// que una CSP estricta bloquearia. connect-src se limita al origen de la API (VITE_API_BASE_URL).
// Los estilos en linea de React (atributo style) obligan a 'unsafe-inline' en style-src.
function cspPlugin(apiBaseUrl: string): Plugin {
  let apiOrigin = "";
  try {
    apiOrigin = new URL(apiBaseUrl).origin;
  } catch {
    // URL relativa (API detras del mismo origen): 'self' ya la cubre.
  }
  const directivas = [
    "default-src 'self'",
    "script-src 'self'",
    "style-src 'self' 'unsafe-inline'",
    "img-src 'self' data: blob:",
    "font-src 'self' data:",
    `connect-src 'self'${apiOrigin ? ` ${apiOrigin}` : ""}`,
    "object-src 'none'",
    "base-uri 'self'",
    "form-action 'self'",
    "frame-ancestors 'none'"
  ].join("; ");

  return {
    name: "sg-csp",
    apply: "build",
    transformIndexHtml() {
      return [
        {
          tag: "meta",
          attrs: { "http-equiv": "Content-Security-Policy", content: directivas },
          injectTo: "head-prepend"
        }
      ];
    }
  };
}

export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, process.cwd(), "VITE_");
  return {
    plugins: [react(), cspPlugin(env.VITE_API_BASE_URL ?? "http://localhost:5080/api")],
    // Sin esto, Vite resuelve el junction de dev (C:\tmp\sg-superapp-web-dev) a la ruta real del
    // repo, que contiene "&" (ProyectoS&G) - ese caracter rompe el parseo de un script generado por
    // Vite y la app carga en blanco. preserveSymlinks mantiene la ruta del junction, sin el "&".
    resolve: {
      preserveSymlinks: true
    }
  };
});

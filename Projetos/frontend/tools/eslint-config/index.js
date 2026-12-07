// Configuração compartilhada do ESLint para o frontend.
//
// Este pacote é um workspace npm isolado porque o typescript-eslint ainda não
// suporta o TypeScript 7 (nativo, sem API JavaScript). Aqui ele usa o
// TypeScript 6.0.3 instalado só neste workspace; o build e o `tsc -b`
// continuam no TypeScript 7 da raiz. Por isso as regras com informação de
// tipos ficam desligadas: a checagem de tipos é feita pelo `tsc -b`.
import js from "@eslint/js";
import reactHooks from "eslint-plugin-react-hooks";
import reactRefresh from "eslint-plugin-react-refresh";
import globals from "globals";
import tseslint from "typescript-eslint";

export default tseslint.config(
  {
    ignores: ["dist/", "node_modules/", "test-results/", "playwright-report/", "tools/"],
  },
  js.configs.recommended,
  ...tseslint.configs.recommended,
  {
    files: ["src/**/*.{ts,tsx}"],
    languageOptions: {
      globals: globals.browser,
    },
    extends: [reactHooks.configs.flat["recommended-latest"], reactRefresh.configs.vite],
  },
  {
    files: ["tests/**/*.ts", "*.config.ts"],
    languageOptions: {
      globals: globals.node,
    },
  },
  {
    rules: {
      "@typescript-eslint/no-unused-vars": [
        "error",
        { argsIgnorePattern: "^_", varsIgnorePattern: "^_", caughtErrorsIgnorePattern: "^_" },
      ],
    },
  },
);

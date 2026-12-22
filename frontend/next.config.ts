import type { NextConfig } from "next";

const nextConfig: NextConfig = {
  // Built as static files (`npm run build` → out/) that the .NET backend serves from wwwroot/.
  output: "export",
  // /dashboard → /dashboard/index.html, which IIS / ASP.NET serve without rewrite rules.
  trailingSlash: true,
  images: { unoptimized: true },
};

export default nextConfig;

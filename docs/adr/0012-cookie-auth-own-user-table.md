# Cookie authentication on our own user table, not ASP.NET Core Identity

Users live in our own table. Passwords are hashed with `PasswordHasher<T>` used standalone, configured to OWASP's PBKDF2-SHA512 iteration count (at least 210,000). Sessions are cookie authentication (HttpOnly, SameSite=Lax, Secure over HTTPS, 14-day sliding expiry), with Data Protection keys persisted to the data directory. Behind a reverse proxy, "over HTTPS" depends on trusting the proxy's forwarded headers (`GhostQuill:TrustedProxies`). Because SameSite=Lax still sends the cookie from sibling subdomains, a cross-origin guard rejects API requests from other origins.

ASP.NET Core Identity is not AOT-compatible, and the required features (register, admin unlock, first user becomes admin, password change and admin reset) are small. Cookie auth and Data Protection are trim-annotated in source but not on Microsoft's official AOT support list, so the walking skeleton must prove them with zero warnings.

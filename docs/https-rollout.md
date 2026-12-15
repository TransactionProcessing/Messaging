# MessagingService HTTPS rollout

MessagingService serves HTTPS only on its existing port `5006`. It does not
provide an HTTP listener. The existing SMTP2GO and The SMS Works endpoints are
unrelated and remain unchanged.

## Configure the HTTPS listener

Set the shared service options environment variables:

```text
ServiceOptions__KestrelOptions__Path=<path to mounted CA-issued PFX>
ServiceOptions__KestrelOptions__Password=<secret-store value>
```

Mount the CA-issued server certificate into the service environment and provide
its password through the deployment secret store. Do not add the certificate,
private key, or password to this repository or a container image. The
certificate must be valid for the hostname callers use, and callers must trust
its issuing CA.

The certificate must be mounted before startup. The service fails to start if
the certificate path is missing or the certificate cannot be loaded; it never
falls back to HTTP. The shared package requires a PFX password.

The container images no longer import repository certificate files or PFX
files. Provision the issuing CA trust into the host/runtime trust store through
the deployment environment so health checks and callers can validate the
certificate chain.

## Renew certificates

MessagingService enables the shared CertificateDefaults rotation by default.
The package checks the mounted file every five seconds once the active
certificate is within one hour of expiry. To change the window, set
`ServiceOptions__KestrelOptions__ReloadBeforeExpiry` to a positive .NET time
span, such as `02:00:00`. Set
`ServiceOptions__KestrelOptions__ReloadEnabled=false` to disable rotation.

Renew externally and atomically replace the PFX at the configured path before
expiry. The replacement must have a matching private key, a valid server
certificate and chain, and a later expiry. Keep the same password or update a
refreshable configuration provider alongside the file. Environment variable
changes generally require a restart. For PEM deployments, configure
`ServiceOptions__KestrelOptions__KeyPath` instead of the password and replace
the certificate and key together by switching a directory symlink.

Invalid, incomplete or missing files leave the active certificate in use and
are retried. Monitor rotation warnings and expiry so a failed renewal can be
corrected before clients reject the expired certificate. New full TLS
handshakes use the replacement after a successful reload. Existing connections
remain usable, and resumed TLS sessions may retain their earlier authentication.
Rotation applies to the shared HTTPS defaults for HTTP/1.1 and HTTP/2.
Explicit endpoint certificates and HTTP/3 do not use this rotation callback.

## Health checks and rollout

Probe `https://localhost:5006/healthui` from a host that trusts the issuing CA.
Also verify that a client with an untrusted root and a client using a hostname
that does not match the certificate both reject the HTTPS connection.

The outbound SecurityService migration is tracked separately in Messaging issue
#458.

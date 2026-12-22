# Accounts quickstart

Open an account, post a deposit, and start a worker to project the balance. Both processes use
Fitz. The API uses generated HTTP endpoints and JSON metadata. The worker runs the same
feature's balance projector and pending-posting reactor.

From the repository root, install the .NET 11 SDK,
[configure package access](../../docs/getting-started.md#configure-package-access), and run:

```sh
docker compose -f example/compose.yaml up -d fitz
dotnet run --project example/quickstart/Acme.Accounts.Quickstart --launch-profile Api
```

The Development API listens on `127.0.0.1:5088`. Its demo headers grant access to a single account
in the `demo` tenant. In another terminal, open the account and post a deposit:

```sh
account_id=01234567-89ab-4cde-8fab-0123456789ab
deposit_id=abcdefab-89ab-4cde-8fab-0123456789ab
account_url="http://127.0.0.1:5088/tenants/demo/accounts/$account_id"

curl -i -X POST -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" "$account_url/open"
curl -i -X POST -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" \
  -H 'Content-Type: application/json' -d "{\"deposit_id\":\"$deposit_id\",\"amount_cents\":500}" \
  "$account_url/deposits"
curl -i -H 'X-Demo-Tenant: demo' -H "X-Demo-Account: $account_id" "$account_url"
```

The deposit returns `204` after the ledger accepts it and the transaction records that outcome.
With a fresh account and the worker stopped, the balance read returns retryable `503`. Start the
worker in a third terminal and repeat the GET to see `200` with `"balance_cents": 500`.

```sh
dotnet run --project example/quickstart/Acme.Accounts.Quickstart --launch-profile Worker
```

Repeat the deposit with the same account, ID, amount, and actor. The API confirms the exact
retry with `204` and the balance remains 500 cents. Changing the amount under the same ID returns
`409`. If the commit acknowledgment is lost, GET `$account_url/postings/$deposit_id` with
the same headers. A recorded intent can remain pending while the ledger outcome is unknown.
The worker reconciles the intent, and an exact caller retry can also finish it. A withdrawal
uses the balance for advisory preflight and records the period ledger's acceptance or refusal.

[Follow the code](../../docs/getting-started.md) ·
[Provider, transport, and recovery qualification](../README.md)

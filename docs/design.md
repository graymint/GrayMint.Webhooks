# Design

What the code holds, what the database holds, and why each is where it is.

## The parts

- **`Messages`**: what a host does with its webhooks. `WebhookMessageService` queues a message and reads how messages and their attempts stand; `WebhookMessage` and `WebhookAttempt` are what it hands back.
- **`Delivery`**: what sends them. `WebhookDeliveryService` is a run: it finds the due messages and gives each free slot the next one. `WebhookTurn` is one message's turn: it claims the message, asks the host for its subscriber, has it sent, and writes what came of it, on the host's schedule (`WebhookSchedule`). `WebhookSender` makes the one request; `WebhookAddressPolicy` says where a request may go; `WebhookSignature` signs it as Standard Webhooks says, or `WebhookEventTokens` makes it a Security Event Token signed with the host's key; `WebhookDeliveryJob` runs the delivery in a host. `IWebhookSubscribers` is the host's.
- **`Persistence`**: the module's own context and rows, internal throughout, with the setup that makes the tables and the session every call holds the database through.

## Why inside the app

A webhook tells of a change the app made, so it has to be queued by the transaction that made the change: a message sent for a change that rolled back, or a change no message tells of, is the fault a queue is there to prevent. That takes a table in the app's own database whatever sends the messages afterwards. With the table there, sending them is one request and a schedule, and a service of its own, with its broker, adds a deployment for it.

What such a service would take away is the sending itself: receivers that are slow, and the reach of a subscriber's address, would be on other machines than the app's. A host gets much of that by running the delivery in hosts of its own, which reach least of its network. An app that outgrows this hands its messages to such a service; the table stays.

## What the database holds

Three tables in the schema `gmwebhook`, made by the setup from the model, with no migrations: `Metadata.SchemaVersion` says which shape they have, and a start refuses another. The setup takes tables of an older version to this one a step at a time, in its own transaction (version 2: a message's address may be null).

- **`Messages`**: one row for each webhook. `MessageId` is the order the messages were queued in, and never leaves the module. `Url` is the address it was queued with, or null for one that goes where its subscriber says. `Uid` is what the message's id is made of, for the host and the receiver: a UUID, so the id tells nothing of how many messages there are and is unique beyond this database. `Status` is `Pending`, `Succeeded` or `Failed`; `NextAttemptTime` is when a pending one is due; `LifetimeMilliseconds` is how long it was queued to live, from which `ExpirationTime` is counted, again when it is put back by hand; `LockToken` and `LockedUntil` are the hold of the delivery at work on it.
- **`Attempts`**: one row for each request made, written with what it did to its message, and never changed.
- **`Metadata`**: one row.

A subscriber's id and a subject compare by every character, their case too, on both databases: one subscriber's messages are never another's whose id differs by its case. Neither ends in white space: SQL Server compares a text as if the spaces at its end were not there, so one that ends so is refused as a message is queued, and names nothing where a message is looked for. No text holds a NUL character, which PostgreSQL refuses and SQL Server keeps.

A host that needs a join with its own tables, as for a report, maps the tables by the names of `WebhooksSchema` and reads them. It changes nothing in them, but for this: with no retention set (below), it removes the messages that are done and old enough itself, and their attempts go with them.

## Retention

With `RetentionPeriod` set, every host that delivers removes, on a job of its own at its start and then an hour after each run, the messages that were delivered or given up longer ago than it, with their attempts, five hundred to a statement: the delivery's loop never waits for it, though the two meet in the database's locks. A pending message is never removed, however old: it is still to go. The look reads each done status on the index of `(Status, NextAttemptTime)`, as a done message's next attempt was due at or before it ended. The statement that removes checks again what it removes, so a message put back by hand since the look, or ended again since, stays, and two hosts that remove at once remove each row once. A run that fails is logged, and the next interval runs it again; a retention is the earliest a message may go, not when it goes. With none set, the module removes nothing.

## Sending now

`SendNow` is for a receiver that is back after being down. It puts each failed message of the subscriber back, as `Retry` does, and makes each pending one that waits for a later attempt due now, with the attempts it had left. It moves only that time, and only of a message no delivery holds: a held one is its delivery's, whose outcome sets the time anyway. A message made due still goes after the older pending ones of its subject; one put back can arrive after a newer message of its subject, as with `Retry`. Each goes as a retry, after every first attempt that is due, as it was tried before or is due later than it was queued: a subscriber's many put back at once take no new message's turn. Turns already under way go on.

## How an attempt ends

| What happened | The message |
| --- | --- |
| `2xx`; for a token, `202` alone | Succeeded. |
| `410` | Failed: the receiver takes it no more. Under a schedule without end, as any other answer. |
| Any other answer, no answer in time, no connection, a name with no public address, a header that can't be sent, a secret that is not base64, no secret or token or both, a payload a token can't carry, no address from the message or its subscriber, or a subscriber's address that the guard refuses | Pending, due after the wait of this attempt's number; failed when the schedule has no next one, or when that wait would pass its expiry. |
| Its expiry passed before an attempt | Failed, with no request. |
| An address it was queued with that is not https, or is a number that is not public | Failed, with no request: no later attempt can find it otherwise. Under a schedule without end, an attempt that failed. |
| The host has no subscriber for it | Failed: the subscriber is no more. Under a schedule without end, an attempt that failed: the host may find it again. |
| The host could not say whose it is, or its turn got to the request too late | Pending, due in a minute, with no attempt counted. |
| The host is stopping | As it was, held no more, with no attempt counted. One claimed in the moment the host stops stays held until its hold runs out. |

Delivery is at least once: a message whose answer is lost, or whose host dies between the request and the write, goes again.

## The order of a subject

A later message of a subscriber and subject is not due while an older one is pending, so they go one at a time, by `MessageId`. That is the order the messages were queued in, and it is the order of the host's changes when its transactions queue for one subject one after another: a message whose transaction commits later than a newer one's can't be seen until then, and the newer one goes first. A host sees to it by changing the subject's own row, such as the order's, before it queues, in the same transaction, which makes a second transaction wait for the first. A message put back by hand goes after those of its subject that were delivered meanwhile.

On SQL Server without `READ_COMMITTED_SNAPSHOT`, a look waits for a transaction that has queued a message, where PostgreSQL does not see the message until it commits: every host's delivery waits as long as that transaction is open. The database's option takes that wait away.

## Where a message may go

`WebhookAddressPolicy` says which addresses are public. In IPv4 they are all but IANA's special ones: this machine, private and shared networks, link-local, documentation, multicast and reserved ranges. In IPv6 they are the global unicast space less its special ranges, so a range that is named later is closed without a change; and an IPv4 address inside an IPv6 one that leads to it is judged as that address. A public address of the sending machine's own network interfaces is closed too: it is the machine itself, reached past its firewall with its own address as the caller's.

`WebhookSender` owns its HTTP client, so no setting of a host lifts the guard: it resolves a name itself as it connects and goes only to such an address of it, follows no redirect, uses no cookie or proxy, and speaks HTTP/1.1, as HTTP/3 connects another way. `AllowInsecureTargets` opens all of it, for development and tests, and for a host whose subscribers' addresses are its own settings, which it checks itself. It is the host's, not a subscriber's: a host with both kinds of subscriber keeps it closed.

The module can't know the public addresses of the host's other servers, or a public address that something else maps to the sending machine. A firewall on the way out of the hosts that deliver closes those.

## Choices

- **The module's own context, not the host's model.** As the other GrayMint modules: its tables are its own to shape, and a host's migrations never hold them. The host's transaction is joined instead.
- **The host says who a subscriber is.** Secrets and headers stay where the host keeps them, are read before every attempt, and are never copied into the queue.
- **A message never goes unsigned.** A subscriber with no secret and no token gets a failed attempt, not a request that nobody can verify.
- **A token signed by the host's own key, as an option.** A receiver that already checks the host's tokens by its published keys checks a message the same way, with no secret to share or change: the module mints the token, owns its four claims and signs it at each attempt, so a host gives settings, not code. It is RFC 8935's push, taken with `202` alone, as a page that answers any address with `200` would take a message nobody read. Standard Webhooks' own asymmetric signature was weighed and left: its key would be one more to publish and rotate.
- **The address is each message's own, unless the host's subscriber says otherwise.** A host that keeps one address for a subscriber passes it as it queues; a host whose subscribers' addresses are its settings gives the address now at each attempt, and may queue with none, so a message that waits long goes where the setting says and nowhere it no longer says.
- **A schedule that ends, unless the host sets one without end.** By default a message is given up after its last attempt, and put back by hand: one that is retried for ever hides a receiver that is gone. A host whose receivers must get every message sets an interval with no most; then nothing but its delivery or its lifetime ends a message, and the registration refuses it without `UndeliveredErrorInterval`, whose errors keep a receiver that is gone from hiding. The schedule is counted by the attempts since a message was queued or put back, so it starts again with `Retry`; the errors by the clock since it was queued.
- **A host's bad setting is an attempt.** A header or a secret that can't be sent fails the attempt, so the message ends with its schedule; counted as a wait, it would go on every minute for ever.
- **One host makes the tables.** The setup runs any number of times, one at a time; a second host that runs it at the same moment fails at its start, and starts at its next try. A version's step is one way: hosts that share the tables are published together, the one that runs the setup first, and a build that goes back needs the tables set back by hand, where their rows allow it: version 2 back to 1 only with no message queued without an address, the column made required again with the version, once every host of version 2 has stopped.
- **A retention the host chooses.** None by default, as the history may be the host's record for longer than any default would guess; a host that sets one has its delivery remove what is done and older, in small statements that never touch a pending message.
- **Sending now by hand, not by itself.** A receiver that is back is told by a person or its host calling `SendNow`; the module never sends a subscriber's failed messages again of its own accord, so a message that one receiver always refuses is not sent for ever.
- **Not included**: an endpoint's suspension after repeated failures; a receiver's verification, which the specification's libraries do.

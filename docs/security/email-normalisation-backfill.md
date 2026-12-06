# Email normalisation — legacy-data backfill (operator runbook)

Since `agenda-buddy-9wy`, every email the domain services write is stored trimmed and lower-cased
(`AgendaBuddy.Library/Tools/Emails.cs`), and every lookup normalises its input the same way. Rows written
**before** that change may still hold mixed-case or padded addresses. Those rows are:

- invisible to their owner's exact-match lookups (`GET /customers/{email}`, the calendar, inbox, …);
- able to coexist with a lower-case duplicate of the same person;
- still reached by account erasure, which alone matches case-insensitively (escaped anchored regex).

Nothing rewrites production data automatically. Run the steps below by hand, against the `agenda_buddy`
database, after a backup — **the cluster has no backups of its own**.

```sh
mongosh "$MONGO_URI/agenda_buddy"
```

## 1. Find mixed-case or padded addresses

A value is non-canonical when it differs from its own trimmed, lower-cased form.

```js
const nonCanonical = field => ({ $expr: { $and: [
  { $eq: [{ $type: `$${field}` }, "string"] },
  { $ne: [`$${field}`, { $toLower: { $trim: { input: `$${field}` } } }] }
] } });

const scalarFields = {
  customers: ["email"],
  providers: ["email"],
  appointments: ["email_customer", "email_provider", "proposed_by"],
  messages: ["sender_email", "recipient_email"],
  notifications: ["recipient_email"],
  notes: ["provider_email"],
  payments: ["customer_email", "provider_email"],
  calendar_blocks: ["email_provider"],
  calendar_feeds: ["owner_email"],
};

for (const [coll, fields] of Object.entries(scalarFields))
  for (const f of fields)
    print(coll, f, db.getCollection(coll).countDocuments(nonCanonical(f)));

// Arrays and embedded copies
print("providers.subscribed_customer_collection",
  db.providers.countDocuments({ subscribed_customer_collection: { $elemMatch: { $regex: /[A-Z]|^\s|\s$/ } } }));
print("customers.subscribed_provider_collection",
  db.customers.countDocuments({ subscribed_provider_collection: { $elemMatch: { $regex: /[A-Z]|^\s|\s$/ } } }));
print("providers.appointments.email_customer",
  db.providers.countDocuments({ "appointments.email_customer": { $regex: /[A-Z]|^\s|\s$/ } }));
```

The collection names are the ones the services register their repositories against (each service's
`Extensions/ServiceCollectionExtension*.cs` and `AgendaBuddy.Library/Extensions/`); the showcase collections hold `provider_email`, `customer_email` and
`reporter_email` the same way and can be added to `scalarFields`.

## 2. Detect duplicates that would collide

Lower-casing must not run while two profiles would collapse onto one address — it would leave two documents
for one identity, and step 4's unique index would then fail to build.

```js
for (const coll of ["customers", "providers"]) {
  print(`-- ${coll}`);
  db.getCollection(coll).aggregate([
    { $group: { _id: { $toLower: { $trim: { input: "$email" } } }, n: { $sum: 1 }, ids: { $push: "$_id" }, emails: { $push: "$email" } } },
    { $match: { n: { $gt: 1 } } }
  ]).forEach(printjson);
}
```

Each group printed is one person with several profiles. Resolve each by hand (keep the document holding the
appointments, subscriptions and consent, merge or delete the rest) **before** step 3. Do not script this — the
right survivor is a judgement call per account.

## 3. Lower-case in place (after review, only when step 2 prints nothing)

```js
const lower = field => ({ [field]: { $toLower: { $trim: { input: `$${field}` } } } });

for (const [coll, fields] of Object.entries(scalarFields))
  for (const f of fields)
    printjson({ coll, f, r: db.getCollection(coll).updateMany(nonCanonical(f), [{ $set: lower(f) }]) });

const lowerArray = field => ({ [field]: { $setUnion: [{ $map: {
  input: { $ifNull: [`$${field}`, []] }, as: "e", in: { $toLower: { $trim: { input: "$$e" } } } } }] } });

printjson(db.providers.updateMany({ subscribed_customer_collection: { $exists: true } },
  [{ $set: lowerArray("subscribed_customer_collection") }]));
printjson(db.customers.updateMany({ subscribed_provider_collection: { $exists: true } },
  [{ $set: lowerArray("subscribed_provider_collection") }]));

// The provider's embedded appointment copies — this is what the calendar reads.
printjson(db.providers.updateMany({ appointments: { $exists: true } }, [{ $set: { appointments: { $map: {
  input: "$appointments", as: "a", in: { $mergeObjects: ["$$a", {
    email_customer: { $toLower: { $trim: { input: "$$a.email_customer" } } },
    email_provider: { $toLower: { $trim: { input: "$$a.email_provider" } } }
  }] } } } } }]));
```

Re-run step 1; every count should be `0`.

**Message threads.** `messages.thread_id` is derived from both participants' addresses. After lower-casing,
re-derive it for any thread that had a mixed-case participant, or that conversation is split in two:

```js
db.messages.find({ thread_id: { $regex: /[A-Z]/ } }).forEach(m => {
  const [a, b] = [m.sender_email, m.recipient_email].sort();
  db.messages.updateOne({ _id: m._id }, { $set: { thread_id: `${a}::${b}` } });
});
```

**Caches.** Profile and services reads are cached for 5 minutes under keys derived from the address; wait out
the TTL (or flush the distributed cache) after the backfill.

## 4. Afterwards: unique indexes

Only once steps 2 and 3 are clean, enforce the invariant in the database:

```js
db.customers.createIndex({ email: 1 }, { unique: true, name: "email_unique" });
db.providers.createIndex({ email: 1 }, { unique: true, name: "email_unique" });
```

These are deliberately **not** created by the services at startup: an existing duplicate would make index
creation fail and stop the service from starting.

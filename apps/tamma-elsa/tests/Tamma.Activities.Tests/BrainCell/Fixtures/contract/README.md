# Shared brain protocol contract

`brain-protocol-contract.v1.json` is copied unchanged from
[tamma-brain](https://github.com/Tam-ma/tamma-brain/blob/38eea6d6d143a1cb59ea58a19e1188d45a48eeaa/schemas/contract/brain-protocol-contract.v1.json)
at commit `38eea6d` (tamma-brain #81). It lists what a cell may send the gateway and the gateway passes to the
client unchanged, and the receipts and answers that come back. The gateway, Elsa and Desktop each check it in their own CI.

To add a step field, call type or enum value: change the file in tamma-brain first, copy it here, then
update the commit above and the checksum in `BrainProtocolContractTests`.

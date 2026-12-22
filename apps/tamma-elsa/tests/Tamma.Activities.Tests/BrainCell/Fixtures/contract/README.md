# Shared brain protocol contract

`brain-protocol-contract.v1.json` is copied unchanged from
[tamma-brain](https://github.com/Tam-ma/tamma-brain/blob/ec7b8d11145433ed910142f16a622abc7c2090a5/schemas/contract/brain-protocol-contract.v1.json)
at commit `ec7b8d1` (tamma-brain #85). It lists what a cell may send the gateway and the gateway passes to the
client unchanged, and the receipts and answers that come back. The gateway, Elsa and Desktop each check it in their own CI.

To add a step field, call type or enum value: change the file in tamma-brain first, copy it here, then
update the commit above and the checksum in `BrainProtocolContractTests`.

# Shared brain protocol contract

`brain-protocol-contract.v1.json` is copied unchanged from
[tamma-brain](https://github.com/Tam-ma/tamma-brain/blob/f2336bdeca3dac4d0514f78bb5352ab342d08d8b/schemas/contract/brain-protocol-contract.v1.json)
at commit `f2336bd` (tamma-brain #80). It lists what a cell may send the gateway and the gateway passes to the
client unchanged, and the receipts and answers that come back. The gateway, Elsa and Desktop each check it in their own CI.

To add a step field, call type or enum value: change the file in tamma-brain first, copy it here, then
update the commit above and the checksum in `BrainProtocolContractTests`.

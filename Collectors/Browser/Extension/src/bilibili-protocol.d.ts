// The production and development extensions share a document. Only builds
// that understand the same checkpoint messages may share its MAIN hook.
declare const enum BiliProtocol {
  Version = 3,
  Channel = `orisumi:bilibili:v${Version}`,
}

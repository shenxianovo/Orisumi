// The production and development extensions share a document. Only builds
// that understand the same page messages may share its MAIN hook.
declare const enum BiliProtocol {
  Version = 5,
  Channel = `orisumi:bilibili:v${Version}`,
}

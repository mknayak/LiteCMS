import { Component, StrictMode, type ErrorInfo, type ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { App } from "./App";
import "./styles.css";

/** Shows what went wrong instead of an empty page when a render error unmounts the app. */
class ErrorScreen extends Component<{ children: ReactNode }, { error: Error | null; info: string }> {
  state = { error: null as Error | null, info: "" };
  static getDerivedStateFromError(error: Error) { return { error }; }
  componentDidCatch(error: Error, info: ErrorInfo) {
    console.error("Studio render error", error, info.componentStack);
    this.setState({ info: info.componentStack ?? "" });
  }
  render() {
    const { error, info } = this.state;
    if (!error) return this.props.children;
    return (
      <div className="center">
        <div className="card" style={{ maxWidth: 720 }}>
          <h2>Something went wrong in Studio</h2>
          <p>Reload to continue; your drafts are saved in LiteCMS. If it happens again, send this to your admin:</p>
          <pre className="small" style={{ whiteSpace: "pre-wrap", maxHeight: 320, overflow: "auto" }}>{`${error.name}: ${error.message}\n${(error.stack ?? "").split("\n").slice(1, 6).join("\n")}${info ? `\n\nIn:${info.split("\n").slice(0, 8).join("\n")}` : ""}`}</pre>
          <button onClick={() => location.reload()}>Reload</button>
        </div>
      </div>
    );
  }
}

createRoot(document.getElementById("root")!, {
  onUncaughtError: (error, info) => console.error("Studio uncaught error", error, info.componentStack),
}).render(<StrictMode><ErrorScreen><App /></ErrorScreen></StrictMode>);

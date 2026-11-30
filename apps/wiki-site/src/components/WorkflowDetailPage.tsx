import { useParams } from 'react-router';
import MarkdownPage from './MarkdownPage';
import WorkflowDiagram from './WorkflowDiagram';

export default function WorkflowDetailPage() {
  const { slug } = useParams();
  return (
    <MarkdownPage>
      {slug && <WorkflowDiagram slug={slug} />}
    </MarkdownPage>
  );
}
